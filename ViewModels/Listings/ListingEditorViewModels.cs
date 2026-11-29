using System.Globalization;
using RentRoad.Services.Listings;
using RentRoad.Models.Enums;
using System.Text.Json.Serialization;

namespace RentRoad.ViewModels.Listings;

/// <summary>Contains only editable scalar values in exact form-compatible strings.</summary>
public sealed record ListingEditorFieldsViewModel(string? Title, string? Description, string? Category, string? Condition,
    string? DailyPriceCad, string? PickupArea, double? Latitude, double? Longitude)
{
    /// <summary>Supplies a translated category label for Razor review without altering the editor's enum string.</summary>
    [JsonIgnore]
    public string CategoryLabel => ListingDisplayText.Category(Enum.TryParse<ListingCategory>(Category, out var value) ? value : null);

    /// <summary>Supplies a translated condition label for Razor review without altering the editor's enum string.</summary>
    [JsonIgnore]
    public string ConditionLabel => ListingDisplayText.Condition(Enum.TryParse<ItemCondition>(Condition, out var value) ? value : null);

    /// <summary>Preserves integer-cent precision when hydrating an owner editor or reviewed snapshot.</summary>
    public static ListingEditorFieldsViewModel FromUpdate(ListingUpdate input) => new(input.Title, input.Description,
        input.Category?.ToString(), input.Condition?.ToString(), input.DailyPriceCents.HasValue
            ? (input.DailyPriceCents.Value / 100m).ToString("0.00", CultureInfo.InvariantCulture) : null,
        input.PickupArea, input.Latitude, input.Longitude);
}

/// <summary>Provides secure application image URLs without storage identifiers.</summary>
public sealed record ListingEditorImageViewModel(int Id, string Url, string? AltText, bool IsPrimary, int DisplayOrder);

/// <summary>Preserves ISO calendar boundaries while also displaying the actual included dates.</summary>
public sealed record ListingEditorPeriodViewModel(int Id, DateOnly StartDate, DateOnly EndDate, string DisplayRange, string? Reason = null)
{
    public DateOnly LastDay => EndDate.AddDays(-1);
}

/// <summary>Projects a private editor snapshot without exposing Identity or Blob Storage internals.</summary>
public sealed record ListingEditorStateViewModel(string Token, int? ListingId, string Status, string OwnerDisplayName,
    ListingEditorFieldsViewModel Fields, IReadOnlyList<ListingEditorImageViewModel> Images,
    IReadOnlyList<ListingEditorPeriodViewModel> Windows, IReadOnlyList<ListingEditorPeriodViewModel> Blocks)
{
    public IReadOnlyList<ListingEditorPeriodViewModel> AvailableDates { get; init; } = [];

    /// <summary>Maps only owner-safe values and same-application image endpoints from a server-only snapshot.</summary>
    public static ListingEditorStateViewModel FromState(ListingEditorState state) => new(state.Token, state.Listing?.ListingId,
        state.Listing?.Status.ToString() ?? "Draft", state.OwnerDisplayName,
        ListingEditorFieldsViewModel.FromUpdate(state.Listing is null ? new ListingUpdate() : ListingFormViewModel.FromListing(state.Listing).ToServiceUpdate()),
        state.Images.OrderBy(image => image.DisplayOrder).ThenBy(image => image.ListingImageId)
            .Select(image => new ListingEditorImageViewModel(image.ListingImageId, $"/listings/{state.Listing!.ListingId}/images/{image.ListingImageId}", image.AltText, image.IsPrimary, image.DisplayOrder)).ToArray(),
        state.Listing?.AvailabilityWindows.Select(window => new ListingEditorPeriodViewModel(window.AvailabilityWindowId,
            window.StartDate, window.EndDate, new ListingAvailabilityViewModel(window.StartDate, window.EndDate).DisplayRange)).ToArray() ?? [],
        state.Listing?.AvailabilityBlocks.Select(block => new ListingEditorPeriodViewModel(block.AvailabilityBlockId,
            block.StartDate, block.EndDate, new ListingAvailabilityViewModel(block.StartDate, block.EndDate).DisplayRange, block.Reason)).ToArray() ?? [])
    {
        AvailableDates = AvailabilityCoverage.AvailablePeriods(
            state.Listing?.AvailabilityWindows.Select(window => new ListingAvailabilityPeriod(window.StartDate, window.EndDate)) ?? [],
            (state.Listing?.AvailabilityBlocks.Select(block => new ListingAvailabilityPeriod(block.StartDate, block.EndDate)) ?? [])
                .Concat(state.Listing?.RentalRequests.Where(request => request.Status is RentalStatus.Approved or RentalStatus.Active)
                    .Select(request => new ListingAvailabilityPeriod(request.StartDate, request.EndDate)) ?? []), DateOnly.MinValue)
            .Select(period => new ListingEditorPeriodViewModel(0, period.StartDate, period.EndDate,
                new ListingAvailabilityViewModel(period.StartDate, period.EndDate).DisplayRange)).ToArray()
    };
}

/// <summary>Describes the exact reviewed fields, private images and outstanding publication requirements.</summary>
public sealed record ListingEditorReviewViewModel(ListingEditorStateViewModel State, string? Nonce, IReadOnlyList<ListingValidationError> Errors)
{
    /// <summary>Overlays reviewed inputs without persisting existing listing edits before confirmation.</summary>
    public static ListingEditorReviewViewModel FromReview(ListingEditorReview review) => new(
        ReviewedState(review), review.Nonce, review.Errors);

    /// <summary>
    /// Shows proposed date ranges in review without describing unpersisted edits as already saved.
    /// </summary>
    /// <param name="review">The authorized publication review and proposed editable details.</param>
    /// <returns>The proposed public preview using existing legacy and reservation restrictions.</returns>
    private static ListingEditorStateViewModel ReviewedState(ListingEditorReview review)
    {
        var state = ListingEditorStateViewModel.FromState(review.State);
        var windows = review.Input.AvailabilityWindows;

        if (windows is null)
        {
            return state with { Fields = ListingEditorFieldsViewModel.FromUpdate(review.Input) };
        }

        var restrictions = state.Blocks.Select(block => new ListingAvailabilityPeriod(block.StartDate, block.EndDate))
            .Concat(review.State.Listing?.RentalRequests.Where(request => request.Status is RentalStatus.Approved or RentalStatus.Active)
                .Select(request => new ListingAvailabilityPeriod(request.StartDate, request.EndDate)) ?? []);
        return state with
        {
            Fields = ListingEditorFieldsViewModel.FromUpdate(review.Input),
            Windows = windows.Select((period,index) => new ListingEditorPeriodViewModel(
                review.Input.AvailabilityWindowIds?[index] ?? 0, period.StartDate, period.EndDate,
                new ListingAvailabilityViewModel(period.StartDate, period.EndDate).DisplayRange)).ToArray(),
            AvailableDates = AvailabilityCoverage.AvailablePeriods(windows, restrictions, DateOnly.MinValue)
                .Select(period => new ListingEditorPeriodViewModel(0,period.StartDate,period.EndDate,
                    new ListingAvailabilityViewModel(period.StartDate,period.EndDate).DisplayRange)).ToArray()
        };
    }
}
