using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Services.Listings;
using RentRoad.Services.Messaging;
using RentRoad.Services.Rentals;
using RentRoad.Services.Storage;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies automatic photo controls, upload limits and safe metadata through protected image endpoints.
/// </summary>
[Collection("Listing photo and calendar workflows")]
public sealed class ListingPhotoWorkflowTests : ListingPhotoTestBase
{
    /// <summary>
    /// Keeps the original file/drop controls while removing duplicate upload and metadata-entry controls.
    /// </summary>
    /// <returns>Completion of actual Razor presentation assertions.</returns>
    [Fact]
    public async Task CreateAndEdit_RenderAutomaticPhotoControlsAndDateRangeLabel()
    {
        foreach (var path in new[] {"/my/listings/create", "/my/listings/5/edit"})
        {
            var html = await owner.GetStringAsync(path);
            Assert.Contains("data-upload-drop", html);
            Assert.Contains("multiple", html);
            Assert.Contains("data-max-photos=\"8\"", html);
            Assert.Contains("data-editor-photos hidden", html);
            Assert.Contains("Add another date range", html);
            Assert.Contains("Cover Photo", html);
            Assert.DoesNotContain("Description for selected photos", html);
            Assert.DoesNotContain("name=\"AltText\"", html);
            Assert.DoesNotContain("Upload selected photos", html);
            Assert.DoesNotContain("data-upload-queue", html);
        }
        using var scope = host.Application.Services.CreateScope();
        Assert.Equal(7, await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Listings.CountAsync());
    }

    /// <summary>
    /// Returns safe acknowledged image identity and rejects a ninth multipart request without any storage writes.
    /// </summary>
    /// <returns>Completion of server cap and safe-response assertions.</returns>
    [Fact]
    public async Task Upload_CapsAtEightAndReturnsOnlySafeImageMetadata()
    {
        var html = await owner.GetStringAsync("/my/listings/3/edit");
        var token = WebUtility.HtmlDecode(Regex.Match(html,"name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
        var uploads = storage.Uploads;
        using var rejected = await UploadAsync(3, token);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("8 photos", await rejected.Content.ReadAsStringAsync());
        Assert.Equal(uploads, storage.Uploads);
        using var accepted = await UploadAsync(5, token);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        using var json = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync());
        var image = json.RootElement.GetProperty("image");
        Assert.True(image.GetProperty("id").GetInt32() > 0);
        Assert.StartsWith("/listings/5/images/", image.GetProperty("url").GetString());
        Assert.False(image.TryGetProperty("blobName", out _));
        Assert.False(image.TryGetProperty("containerName", out _));
        Assert.False(image.TryGetProperty("originalFileName", out _));
        Assert.Equal(JsonValueKind.Null, image.GetProperty("altText").ValueKind);
    }

    /// <summary>
    /// Sends one genuine protected upload against a private fixture.
    /// </summary>
    /// <param name="listing">The synthetic owner listing.</param>
    /// <param name="token">The issued anti-forgery token.</param>
    /// <returns>The multipart endpoint response.</returns>
    private Task<HttpResponseMessage> UploadAsync(int listing, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/my/listings/{listing}/images/upload");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var content = new MultipartFormDataContent();
        content.Add(new StringContent(token), "__RequestVerificationToken");
        var file = new ByteArrayContent(InMemoryListingImageStorage.Png);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        content.Add(file, "File", "new.png");
        request.Content = content;
        return owner.SendAsync(request);
    }

}
