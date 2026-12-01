using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Options;
using RentRoad.Controllers;
using RentRoad.Models;
using RentRoad.Services.Listings;
using RentRoad.Services.Storage;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Exercises image MVC input binding, safe metadata, stream ownership, and explicit partial outcomes without live resources.
/// </summary>
public sealed class ListingImageMvcTests : IDisposable
{
    private readonly OwnerMvcTestContext mvc = new();
    private readonly ListingImageServiceStub service = new();

    /// <summary>Keeps explicit cleanup receipts in editor JSON even when refreshing metadata fails afterward.</summary>
    [Fact]
    public async Task EditorDeletion_ReportsPartialSuccessWhenRefreshFails()
    {
        service.DeleteResult = PendingDeletion();
        service.MetadataResult = ListingServiceResult<IReadOnlyList<ListingImage>>.Failure(ListingServiceStatus.StorageFailed);
        var controller = Owner();
        controller.Request.Headers.Accept = "application/json";
        var result = Assert.IsType<ObjectResult>(await controller.DeleteAsync(17, 23));
        Assert.Equal(409, result.StatusCode);
        var json = JsonSerializer.Serialize(result.Value);
        Assert.Contains("CleanupPending", json);
        Assert.Contains("\"metadataRemoved\":true", json);
        Assert.Contains("\"blobRemoved\":false", json);
        Assert.DoesNotContain("BlobName", json);
    }

    /// <summary>
    /// Releases only the isolated MVC framework provider.
    /// </summary>
    public void Dispose() => mvc.Dispose();

    /// <summary>
    /// Verifies management metadata is projected without container/blob fields or entity serialization.
    /// </summary>
    [Fact]
    public async Task IndexAsync_ReturnsSafeOwnerMetadata()
    {
        var view = Assert.IsType<ViewResult>(await Owner().IndexAsync(17));
        Assert.Equal("Index", view.ViewName);
        var model = Assert.IsType<ListingImageManagementViewModel>(view.Model);
        Assert.Equal(17, model.ListingId);
        Assert.Equal("Stored title", model.ListingTitle);
        Assert.Equal("5 MiB", model.MaxImageSizeLabel);
        var image = Assert.Single(model.Images);
        Assert.Equal(23, image.Image.ListingImageId);
        Assert.Equal("camera.png", image.OriginalFileName);
        Assert.Equal(8, image.SizeBytes);
        Assert.Equal(new[] { 23 }, model.ImageIds);
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(model));
        Assert.Equal(new[] { "Read" }, service.Calls);
    }

    /// <summary>
    /// Verifies upload parameters reach the existing service and input streams are disposed before redirect completion.
    /// </summary>
    [Fact]
    public async Task UploadAsync_DelegatesAndDisposesItsInputStream()
    {
        var file = File();
        var controller = Owner();
        using var cancellation = new CancellationTokenSource();

        var result = Assert.IsType<RedirectToActionResult>(await controller.UploadAsync(17,
            new ListingImageUploadViewModel { File = file, AltText = "Camera" }, cancellation.Token));

        Assert.Equal("Index", result.ActionName);
        Assert.Equal(17, result.RouteValues!["listingId"]);
        Assert.Same(controller.User, service.Principal);
        Assert.Equal("image/png", service.ContentType);
        Assert.Equal("camera.png", service.FileName);
        Assert.Equal("Camera", service.AltText);
        Assert.Equal(cancellation.Token, service.Token);
        Assert.Throws<ObjectDisposedException>(() => service.UploadedStream!.ReadByte());
        Assert.Equal(new[] { "Upload" }, service.Calls);
    }

    /// <summary>
    /// Verifies missing files are field errors and no upload is attempted before an authorized metadata refresh.
    /// </summary>
    [Fact]
    public async Task UploadAsync_RejectsMissingFiles()
    {
        var controller = Owner();
        var view = Assert.IsType<ViewResult>(await controller.UploadAsync(17, new ListingImageUploadViewModel { AltText = "Retained" }));
        Assert.Equal(400, view.StatusCode);
        Assert.NotEmpty(controller.ModelState["File"]!.Errors);
        Assert.Equal("Retained", Assert.IsType<ListingImageManagementViewModel>(view.Model).AltText);
        Assert.Equal(new[] { "Read" }, service.Calls);
    }

    /// <summary>
    /// Verifies service byte-validation errors map to the file field without retaining a disposed file object in the response.
    /// </summary>
    [Fact]
    public async Task UploadAsync_RetainsAltTextAndMapsValidationErrors()
    {
        service.MutationResult = ListingServiceResult<ListingImage>.Failure(ListingServiceStatus.ValidationFailed,
            new ListingValidationError("Images", "Choose a valid image."));
        var controller = Owner();

        var view = Assert.IsType<ViewResult>(await controller.UploadAsync(17, new ListingImageUploadViewModel { File = File(), AltText = "Retained" }));

        Assert.Equal(400, view.StatusCode);
        var model = Assert.IsType<ListingImageManagementViewModel>(view.Model);
        Assert.Equal("Retained", model.AltText);
        Assert.Null(model.File);
        Assert.NotEmpty(controller.ModelState["File"]!.Errors);
        Assert.Throws<ObjectDisposedException>(() => service.UploadedStream!.ReadByte());
        Assert.Equal(new[] { "Upload", "Read" }, service.Calls);
    }

    /// <summary>
    /// Verifies deletion, primary selection, and reordering delegate IDs/order and use PRG on complete success.
    /// </summary>
    [Theory]
    [InlineData("Delete")]
    [InlineData("Primary")]
    [InlineData("Order")]
    public async Task ImageMutations_DelegateAndRedirect(string operation)
    {
        var result = Assert.IsType<RedirectToActionResult>(await InvokeAsync(Owner(), operation));
        Assert.Equal("Index", result.ActionName);
        Assert.Equal(17, result.RouteValues!["listingId"]);
        Assert.Equal(new[] { operation }, service.Calls);
        Assert.Equal(17, service.ListingId);
        if (operation == "Order") Assert.Equal(new[] { 23, 29 }, service.ImageIds);
        else Assert.Equal(23, service.ImageId);
    }

    /// <summary>
    /// Verifies partial deletion is not redirected or reported as a rollback/complete storage deletion.
    /// </summary>
    [Fact]
    public async Task DeleteAsync_PreservesCleanupPendingState()
    {
        service.DeleteResult = PendingDeletion();
        service.MetadataResult = ListingServiceResult<IReadOnlyList<ListingImage>>.Success(Array.Empty<ListingImage>());

        var view = Assert.IsType<ViewResult>(await Owner().DeleteAsync(17, 23));

        Assert.Equal(409, view.StatusCode);
        var model = Assert.IsType<ListingImageManagementViewModel>(view.Model);
        Assert.Empty(model.Images);
        Assert.Equal(ListingServiceStatus.CleanupPending, model.Outcome!.Status);
        Assert.True(model.Outcome.MetadataRemoved);
        Assert.False(model.Outcome.BlobRemoved);
        Assert.NotEmpty(model.Outcome.Errors);
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(model));
    }

    /// <summary>
    /// Verifies a failed metadata refresh cannot discard known partial-deletion information.
    /// </summary>
    [Fact]
    public async Task DeleteAsync_RetainsPartialOutcomeWhenRefreshFails()
    {
        service.DeleteResult = PendingDeletion();
        service.MetadataResult = ListingServiceResult<IReadOnlyList<ListingImage>>.Failure(ListingServiceStatus.PersistenceFailed);

        var result = Assert.IsType<ObjectResult>(await Owner().DeleteAsync(17, 23));

        Assert.Equal(409, result.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(result.Value);
        var operation = Assert.IsType<ListingImageOperationViewModel>(problem.Extensions["operation"]);
        Assert.True(operation.MetadataRemoved);
        Assert.False(operation.BlobRemoved);
        Assert.Equal(ListingServiceStatus.CleanupPending, operation.Status);
    }

    /// <summary>
    /// Verifies conflict/reconciliation/storage failures remain explicit instead of becoming successful redirects.
    /// </summary>
    [Theory]
    [InlineData(ListingServiceStatus.ValidationFailed, 400)]
    [InlineData(ListingServiceStatus.Conflict, 409)]
    [InlineData(ListingServiceStatus.InvalidState, 409)]
    [InlineData(ListingServiceStatus.ReconciliationRequired, 409)]
    [InlineData(ListingServiceStatus.StorageFailed, 503)]
    [InlineData(ListingServiceStatus.PersistenceFailed, 503)]
    [InlineData(ListingServiceStatus.CleanupPending, 409)]
    public async Task UploadAsync_ReportsUnsuccessfulOutcomes(ListingServiceStatus status, int code)
    {
        service.MutationResult = ListingServiceResult<ListingImage>.Failure(status, new ListingValidationError("Images", "Operation incomplete."));
        var result = Assert.IsType<ViewResult>(await Owner().UploadAsync(17, new ListingImageUploadViewModel { File = File() }));
        Assert.Equal(code, result.StatusCode);
        var outcome = Assert.IsType<ListingImageManagementViewModel>(result.Model).Outcome!;
        Assert.Equal(status, outcome.Status);
        Assert.Null(outcome.MetadataRemoved);
        Assert.Null(outcome.BlobRemoved);
    }

    /// <summary>
    /// Verifies owner auth/resource failures return terminal responses without exposing a management model.
    /// </summary>
    [Theory]
    [InlineData(ListingServiceStatus.Unauthenticated)]
    [InlineData(ListingServiceStatus.Forbidden)]
    [InlineData(ListingServiceStatus.NotFound)]
    public async Task OwnerEndpoints_HandleAuthorizationAndMissingResources(ListingServiceStatus status)
    {
        service.MutationResult = ListingServiceResult<ListingImage>.Failure(status);
        service.DeleteResult = ListingServiceResult<ListingImageDeletion>.Failure(status);
        service.MetadataResult = ListingServiceResult<IReadOnlyList<ListingImage>>.Failure(status);
        service.OrderResult = ListingServiceResult<IReadOnlyList<ListingImage>>.Failure(status);
        foreach (var operation in new[] { "Upload", "Delete", "Primary", "Order", "Read" })
        {
            var result = await InvokeAsync(Owner(), operation);
            if (status == ListingServiceStatus.Unauthenticated) Assert.IsType<ChallengeResult>(result);
            else if (status == ListingServiceStatus.Forbidden) Assert.IsType<ForbidResult>(result);
            else Assert.IsType<NotFoundResult>(result);
        }
    }

    /// <summary>
    /// Verifies ordering errors preserve submitted order and malformed IDs do not reach a write operation.
    /// </summary>
    [Fact]
    public async Task Ordering_PreservesSubmittedValuesAndBindingErrors()
    {
        service.OrderResult = ListingServiceResult<IReadOnlyList<ListingImage>>.Failure(ListingServiceStatus.ValidationFailed,
            new ListingValidationError("Images", "Supply every image once."));
        var controller = Owner();
        var input = new ListingImageOrderViewModel { ImageIds = new() { 23, 23 } };
        var result = Assert.IsType<ViewResult>(await controller.SetDisplayOrderAsync(17, input));
        Assert.Equal(400, result.StatusCode);
        Assert.Equal(new[] { 23, 23 }, Assert.IsType<ListingImageManagementViewModel>(result.Model).ImageIds);
        Assert.NotEmpty(controller.ModelState["ImageIds"]!.Errors);
        Assert.Equal(new[] { 23, 23 }, service.ImageIds);
        service.MetadataResult = null;
        service.Calls.Clear();
        controller = Owner();
        input = new ListingImageOrderViewModel();
        Assert.False(await controller.TryUpdateModelAsync(input, "", new FormValueProvider(BindingSource.Form,
            new FormCollection(new Dictionary<string, StringValues> { ["ImageIds[0]"] = "bad" }), CultureInfo.InvariantCulture)));
        var view = Assert.IsType<ViewResult>(await controller.SetDisplayOrderAsync(17, input));
        Assert.Equal(400, view.StatusCode);
        Assert.Equal(new[] { "Read" }, service.Calls);
        Assert.Equal("bad", controller.ModelState["ImageIds[0]"]!.AttemptedValue);
    }

    /// <summary>
    /// Verifies unknown storage/ownership fields are ignored by both image input contracts.
    /// </summary>
    [Fact]
    public async Task FormBinding_PreventsOverposting()
    {
        var fields = new Dictionary<string, StringValues>
        {
            ["AltText"] = "Allowed", ["OwnerId"] = "attacker", ["BlobName"] = "private-blob", ["ContainerName"] = "other",
            ["ListingId"] = "999", ["ImageId"] = "999", ["IsPrimary"] = "true", ["DisplayOrder"] = "99",
            ["ImageIds[0]"] = "23", ["ImageIds[1]"] = "29"
        };
        var upload = new ListingImageUploadViewModel { File = File() };
        var controller = Owner();
        Assert.True(await controller.TryUpdateModelAsync(upload, "", new FormValueProvider(BindingSource.Form, new FormCollection(fields), CultureInfo.InvariantCulture)));
        await controller.UploadAsync(17, upload);
        Assert.Equal(17, service.ListingId);
        Assert.Equal("Allowed", service.AltText);
        Assert.Same(controller.User, service.Principal);
        var order = new ListingImageOrderViewModel();
        Assert.True(await controller.TryUpdateModelAsync(order, "", new FormValueProvider(BindingSource.Form, new FormCollection(fields), CultureInfo.InvariantCulture)));
        await controller.SetDisplayOrderAsync(17, order);
        Assert.Equal(new[] { 23, 29 }, service.ImageIds);
        Assert.DoesNotContain(typeof(ListingImageUploadViewModel).GetProperties(), property => property.Name is "OwnerId" or "BlobName" or "ContainerName" or "IsPrimary");
    }

    /// <summary>
    /// Verifies streaming transfers disposal to the real MVC file executor and sends safe response headers.
    /// </summary>
    [Fact]
    public async Task Delivery_StreamsWithoutUrlsAndDisposesAfterExecution()
    {
        var stream = new MemoryStream(new byte[] { 1, 2, 3 });
        service.DownloadResult = ListingServiceResult<BlobImageDownload>.Success(new BlobImageDownload(stream, "image/png", 3));
        var controller = Content();
        await using var response = new MemoryStream();
        controller.Response.Body = response;

        var file = Assert.IsType<FileStreamResult>(await controller.GetAsync(17, 23));

        Assert.True(stream.CanRead);
        Assert.Equal("image/png", file.ContentType);
        Assert.False(file.EnableRangeProcessing);
        Assert.True(string.IsNullOrEmpty(file.FileDownloadName));
        Assert.Contains("no-store", controller.Response.Headers.CacheControl.ToString());
        Assert.Equal("nosniff", controller.Response.Headers.XContentTypeOptions.ToString());
        await file.ExecuteResultAsync(new ActionContext(controller.HttpContext, new RouteData(), new ControllerActionDescriptor()));
        Assert.Equal(new byte[] { 1, 2, 3 }, response.ToArray());
        Assert.False(stream.CanRead);
        Assert.Equal(new[] { "Download" }, service.Calls);
    }

    /// <summary>
    /// Verifies delivery errors use image-appropriate status responses instead of login/access-denied redirects or raw storage messages.
    /// </summary>
    [Theory]
    [InlineData(ListingServiceStatus.NotFound, 404)]
    [InlineData(ListingServiceStatus.Unauthenticated, 401)]
    [InlineData(ListingServiceStatus.Forbidden, 403)]
    [InlineData(ListingServiceStatus.ValidationFailed, 400)]
    [InlineData(ListingServiceStatus.Conflict, 409)]
    [InlineData(ListingServiceStatus.StorageFailed, 503)]
    [InlineData(ListingServiceStatus.PersistenceFailed, 503)]
    public async Task Delivery_MapsFailuresWithoutLeakingStorage(ListingServiceStatus status, int code)
    {
        service.DownloadResult = ListingServiceResult<BlobImageDownload>.Failure(status, new ListingValidationError("", "private-storage-details"));
        var result = await Content().GetAsync(17, 23);
        Assert.Equal(code, Assert.IsAssignableFrom<Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult>(result).StatusCode);
        if (result is ObjectResult problem) Assert.DoesNotContain("private-storage", JsonSerializer.Serialize(problem.Value));
    }

    /// <summary>
    /// Verifies cancellation is propagated to image services rather than converted to validation or storage failures.
    /// </summary>
    [Fact]
    public async Task ImageActions_ForwardCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Owner().IndexAsync(17, cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Content().GetAsync(17, 23, cancellation.Token));
        Assert.Equal(cancellation.Token, service.Token);
    }

    /// <summary>
    /// Creates an isolated owner controller without executing the application entry point.
    /// </summary>
    private ListingImagesController Owner() => mvc.ConfigureController(new ListingImagesController(service, new OwnerListingServiceStub(), Options.Create(new BlobImageStorageOptions())), "ListingImages");

    /// <summary>
    /// Creates an isolated delivery controller with normal MVC result executors.
    /// </summary>
    private ListingImageContentController Content() => mvc.ConfigureController(new ListingImageContentController(service), "ListingImageContent");

    /// <summary>
    /// Supplies an in-memory form upload without creating a filesystem image.
    /// </summary>
    private static IFormFile File() => new FormFile(new MemoryStream(new byte[8]), 0, 8, "File", "camera.png")
        { Headers = new HeaderDictionary(), ContentType = "image/png" };

    /// <summary>
    /// Supplies a partial result confirming metadata removal while physical cleanup remains unresolved.
    /// </summary>
    private static ListingServiceResult<ListingImageDeletion> PendingDeletion() => new(ListingServiceStatus.CleanupPending,
        new ListingImageDeletion(23, true, false), new[] { new ListingValidationError("Images", "Blob cleanup is pending.") });

    /// <summary>
    /// Invokes a selected owner endpoint for shared authorization/PRG assertions.
    /// </summary>
    private static Task<IActionResult> InvokeAsync(ListingImagesController controller, string operation) => operation switch
    {
        "Upload" => controller.UploadAsync(17, new ListingImageUploadViewModel { File = File() }),
        "Delete" => controller.DeleteAsync(17, 23), "Primary" => controller.SetPrimaryAsync(17, 23),
        "Order" => controller.SetDisplayOrderAsync(17, new ListingImageOrderViewModel { ImageIds = new() { 23, 29 } }),
        _ => controller.IndexAsync(17)
    };
}
