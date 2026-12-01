using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ActionConstraints;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using RentRoad.Controllers;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Executes real authorization and anti-forgery filters with ephemeral keys and inspects narrow availability binding metadata.
/// </summary>
public sealed class ListingAvailabilityMvcSecurityTests : IDisposable
{
    private readonly OwnerMvcTestContext mvc = new();

    /// <summary>
    /// Releases only ephemeral framework services.
    /// </summary>
    public void Dispose() => mvc.Dispose();

    /// <summary>
    /// Verifies every availability route requires authentication before any private calendar information is returned.
    /// </summary>
    [Fact]
    public async Task AvailabilityRoutes_RequireAuthentication()
    {
        var actions = Actions();
        Assert.Equal(8, actions.Length);
        foreach (var action in actions)
        {
            Assert.StartsWith("my/listings/{listingId:int}/availability", action.AttributeRouteInfo!.Template);
            Assert.Empty(action.EndpointMetadata.OfType<IAllowAnonymous>());
            var policy = await AuthorizationPolicy.CombineAsync(mvc.Services.GetRequiredService<IAuthorizationPolicyProvider>(), action.EndpointMetadata.OfType<IAuthorizeData>());
            Assert.NotNull(policy);
            var filter = new AuthorizeFilter(policy!);
            var denied = new AuthorizationFilterContext(new ActionContext(mvc.HttpContext(new ClaimsPrincipal(new ClaimsIdentity())), new RouteData(), action), new List<IFilterMetadata> { filter });
            await filter.OnAuthorizationAsync(denied);
            Assert.IsType<ChallengeResult>(denied.Result);
            var allowed = new AuthorizationFilterContext(new ActionContext(mvc.HttpContext(), new RouteData(), action), new List<IFilterMetadata> { filter });
            await filter.OnAuthorizationAsync(allowed);
            Assert.Null(allowed.Result);
        }
    }

    /// <summary>
    /// Verifies all seven mutation routes validate real user-bound anti-forgery tokens.
    /// </summary>
    [Theory]
    [InlineData("Missing")]
    [InlineData("Tampered")]
    [InlineData("DifferentUser")]
    [InlineData("Valid")]
    public async Task AvailabilityPosts_EnforceAntiForgery(string scenario)
    {
        var posts = Actions().Where(action => action.ActionConstraints!.OfType<HttpMethodActionConstraint>().Any(constraint => constraint.HttpMethods.Contains("POST"))).ToArray();
        Assert.Equal(7, posts.Length);
        var antiforgery = mvc.Services.GetRequiredService<IAntiforgery>();
        var options = mvc.Services.GetRequiredService<IOptions<AntiforgeryOptions>>().Value;
        foreach (var action in posts)
        {
            var factory = Assert.Single(action.FilterDescriptors.Select(descriptor => descriptor.Filter).OfType<ValidateAntiForgeryTokenAttribute>());
            var filter = Assert.IsAssignableFrom<IAsyncAuthorizationFilter>(((IFilterFactory)factory).CreateInstance(mvc.Services));
            var tokens = antiforgery.GetAndStoreTokens(mvc.HttpContext());
            var http = mvc.HttpContext(scenario == "DifferentUser" ? OwnerMvcTestContext.Principal("other") : null);
            http.Request.Method = "POST";
            http.Request.ContentType = "application/x-www-form-urlencoded";
            if (scenario != "Missing")
            {
                http.Request.Headers.Cookie = $"{options.Cookie.Name}={tokens.CookieToken}";
                http.Request.Form = new FormCollection(new Dictionary<string, StringValues> { [options.FormFieldName] = scenario == "Tampered" ? "invalid" : tokens.RequestToken });
            }
            var filtered = new AuthorizationFilterContext(new ActionContext(http, new RouteData(), action), new List<IFilterMetadata> { filter });

            await filter.OnAuthorizationAsync(filtered);

            if (scenario == "Valid") Assert.Null(filtered.Result);
            else Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeActionResult>(filtered.Result).StatusCode);
        }
    }

    /// <summary>
    /// Verifies route-selected relationship IDs cannot be overridden by body fields and no entities are action input contracts.
    /// </summary>
    [Fact]
    public void AvailabilityBinding_ContainsOnlyEditableDateContracts()
    {
        foreach (var action in Actions())
        {
            foreach (var id in action.Parameters.Where(parameter => parameter.Name is "listingId" or "windowId" or "blockId"))
                Assert.Equal(BindingSource.Path, id.BindingInfo!.BindingSource);
            foreach (var input in action.Parameters.Where(parameter => parameter.Name == "input"))
            {
                Assert.Equal(BindingSource.Form, input.BindingInfo!.BindingSource);
                Assert.Equal("", input.BindingInfo.BinderModelName);
                Assert.Contains(input.ParameterType, new[] { typeof(ListingAvailabilityWindowInputViewModel), typeof(ListingAvailabilityBlockInputViewModel), typeof(ListingAvailabilityReplacementViewModel) });
            }
        }
        Assert.Equal(new[] { "LastDay", "StartDate" }, typeof(ListingAvailabilityWindowInputViewModel).GetProperties().Select(property => property.Name).OrderBy(name => name));
        Assert.Equal(new[] { "LastDay", "Reason", "StartDate" }, typeof(ListingAvailabilityBlockInputViewModel).GetProperties().Select(property => property.Name).OrderBy(name => name));
        Assert.Equal("Windows", Assert.Single(typeof(ListingAvailabilityReplacementViewModel).GetProperties()).Name);
    }

    /// <summary>
    /// Reads actual MVC action descriptors without hosting the application or accessing live resources.
    /// </summary>
    private ControllerActionDescriptor[] Actions() => mvc.Services.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors.Items
        .OfType<ControllerActionDescriptor>().Where(action => action.ControllerTypeInfo.AsType() == typeof(ListingAvailabilityController)).ToArray();
}
