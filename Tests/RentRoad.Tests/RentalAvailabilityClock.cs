using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.Services.Rentals;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Supplies a stable UTC cutoff exclusively for isolated Task 13C fixtures.
/// </summary>
public sealed class RentalAvailabilityClock : TimeProvider
{
    /// <inheritdoc />
    public override DateTimeOffset GetUtcNow() => new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
}
