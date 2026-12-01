using Microsoft.AspNetCore.Identity;
using RentRoad.Models;

namespace RentRoad.Tests;

/// <summary>Supplies an Identity display user for database-free Razor tests; all account mutations are rejected.</summary>
internal sealed class NavigationUserStore : IUserStore<ApplicationUser>
{
    /// <summary>Releases no external resources.</summary>
    public void Dispose() { }
    /// <summary>Returns the synthetic user's identifier.</summary>
    public Task<string> GetUserIdAsync(ApplicationUser user, CancellationToken cancellationToken) => Task.FromResult(user.Id);
    /// <summary>Returns the synthetic username.</summary>
    public Task<string?> GetUserNameAsync(ApplicationUser user, CancellationToken cancellationToken) => Task.FromResult(user.UserName);
    /// <summary>Rejects account mutation outside the navigation test scope.</summary>
    public Task SetUserNameAsync(ApplicationUser user, string? userName, CancellationToken cancellationToken) => throw new InvalidOperationException();
    /// <summary>Returns the synthetic normalized username.</summary>
    public Task<string?> GetNormalizedUserNameAsync(ApplicationUser user, CancellationToken cancellationToken) => Task.FromResult(user.NormalizedUserName);
    /// <summary>Rejects account mutation outside the navigation test scope.</summary>
    public Task SetNormalizedUserNameAsync(ApplicationUser user, string? normalizedName, CancellationToken cancellationToken) => throw new InvalidOperationException();
    /// <summary>Rejects account creation outside the navigation test scope.</summary>
    public Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken cancellationToken) => throw new InvalidOperationException();
    /// <summary>Rejects account updates outside the navigation test scope.</summary>
    public Task<IdentityResult> UpdateAsync(ApplicationUser user, CancellationToken cancellationToken) => throw new InvalidOperationException();
    /// <summary>Rejects account deletion outside the navigation test scope.</summary>
    public Task<IdentityResult> DeleteAsync(ApplicationUser user, CancellationToken cancellationToken) => throw new InvalidOperationException();
    /// <summary>Returns a display-only user without opening a database.</summary>
    public Task<ApplicationUser?> FindByIdAsync(string userId, CancellationToken cancellationToken) =>
        Task.FromResult<ApplicationUser?>(new ApplicationUser { Id = userId, DisplayName = "Display Visitor" });
    /// <summary>Supplies no authentication lookup, since navigation tests never sign users in.</summary>
    public Task<ApplicationUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) => Task.FromResult<ApplicationUser?>(null);
}
