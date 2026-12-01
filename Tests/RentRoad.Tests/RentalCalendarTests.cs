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
/// Verifies the rental request calendar retains its accessible date-input activation controls.
/// </summary>
[Collection("Listing photo and calendar workflows")]
public sealed class RentalCalendarTests : ListingPhotoTestBase
{
    /// <summary>
    /// Leaves rental dates and their single accessible main-input activation intact.
    /// </summary>
    /// <returns>Completion of request-form contract assertions.</returns>
    [Fact]
    public async Task RentalCalendar_HasNoDuplicateTriggerButtons()
    {
        owner.DefaultRequestHeaders.Remove("X-Test-Owner");
        owner.DefaultRequestHeaders.Add("X-Test-Renter", "true");
        var html = await owner.GetStringAsync("/listings/1/request");
        Assert.DoesNotContain("data-date-open", html);
        Assert.Contains("id=\"FirstDay\"", html);
        Assert.Contains("id=\"LastDay\"", html);
        Assert.Contains("id=\"rental-calendar\"", html);
        Assert.Contains("rental-date-picker.js", html);
    }

}
