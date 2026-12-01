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
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using RentRoad.Controllers;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Executes real authorization and anti-forgery filters using only in-memory framework services and protection keys.
/// </summary>
public sealed class OwnerListingSecurityTests : IDisposable
{
    private readonly OwnerMvcTestContext mvc = new();

    /// <summary>
    /// Releases ephemeral framework services without persisting any keys or request data.
    /// </summary>
    public void Dispose() => mvc.Dispose();

    /// <summary>
    /// Verifies every owner route requires authentication and public listing routes retain explicit anonymous access.
    /// </summary>
    [Fact]
    public async Task OwnerRoutes_RequireAuthenticationWhilePublicRoutesStayAnonymous()
    {
        var all = mvc.Services.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors.Items.OfType<ControllerActionDescriptor>().ToArray();
        var owner = all.Where(action => action.ControllerTypeInfo.AsType() == typeof(MyListingsController)).ToArray();
        Assert.Equal(8, owner.Length);
        Assert.All(owner, action => Assert.StartsWith("my/listings", action.AttributeRouteInfo!.Template));
        foreach (var action in owner)
        {
            Assert.Empty(action.EndpointMetadata.OfType<IAllowAnonymous>());
            var policy = await AuthorizationPolicy.CombineAsync(mvc.Services.GetRequiredService<IAuthorizationPolicyProvider>(),
                action.EndpointMetadata.OfType<IAuthorizeData>());
            Assert.NotNull(policy);
            var filter = new AuthorizeFilter(policy!);
            var anonymous = mvc.HttpContext(new ClaimsPrincipal(new ClaimsIdentity()));
            var denied = new AuthorizationFilterContext(new ActionContext(anonymous, new RouteData(), action), new List<IFilterMetadata> { filter });
            await filter.OnAuthorizationAsync(denied);
            Assert.IsType<ChallengeResult>(denied.Result);
            var authenticated = new AuthorizationFilterContext(new ActionContext(mvc.HttpContext(), new RouteData(), action), new List<IFilterMetadata> { filter });
            await filter.OnAuthorizationAsync(authenticated);
            Assert.Null(authenticated.Result);
        }
        var publicActions = all.Where(action => action.ControllerTypeInfo.AsType() == typeof(ListingsController)).ToArray();
        Assert.Equal(2, publicActions.Length);
        Assert.All(publicActions, action => Assert.Single(action.EndpointMetadata.OfType<IAllowAnonymous>()));
    }

    /// <summary>
    /// Verifies every POST resolves a real anti-forgery filter and rejects absent, tampered, or different-user tokens.
    /// </summary>
    [Theory]
    [InlineData("Missing")]
    [InlineData("Tampered")]
    [InlineData("DifferentUser")]
    [InlineData("Valid")]
    public async Task OwnerPosts_EnforceRealAntiForgeryValidation(string scenario)
    {
        var posts = OwnerActions().Where(action => action.ActionConstraints!.OfType<HttpMethodActionConstraint>()
            .Any(constraint => constraint.HttpMethods.Contains("POST"))).ToArray();
        Assert.Equal(5, posts.Length);
        var antiforgery = mvc.Services.GetRequiredService<IAntiforgery>();
        var options = mvc.Services.GetRequiredService<IOptions<AntiforgeryOptions>>().Value;
        foreach (var action in posts)
        {
            var attribute = Assert.Single(action.FilterDescriptors.Select(descriptor => descriptor.Filter).OfType<ValidateAntiForgeryTokenAttribute>());
            var filter = Assert.IsAssignableFrom<IAsyncAuthorizationFilter>(((IFilterFactory)attribute).CreateInstance(mvc.Services));
            var tokens = antiforgery.GetAndStoreTokens(mvc.HttpContext());
            var context = mvc.HttpContext(scenario == "DifferentUser" ? OwnerMvcTestContext.Principal("other") : null);
            context.Request.Method = "POST";
            context.Request.ContentType = "application/x-www-form-urlencoded";
            if (scenario != "Missing")
            {
                context.Request.Headers.Cookie = $"{options.Cookie.Name}={tokens.CookieToken}";
                context.Request.Form = new FormCollection(new Dictionary<string, StringValues>
                {
                    [options.FormFieldName] = scenario == "Tampered" ? "invalid-token" : tokens.RequestToken
                });
            }
            var filtered = new AuthorizationFilterContext(new ActionContext(context, new RouteData(), action), new List<IFilterMetadata> { filter });

            await filter.OnAuthorizationAsync(filtered);

            if (scenario == "Valid") Assert.Null(filtered.Result);
            else Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeActionResult>(filtered.Result).StatusCode);
        }
    }

    /// <summary>
    /// Verifies route IDs and scalar-only form parameters are the only binding surfaces for mutation actions.
    /// </summary>
    [Fact]
    public void OwnerActions_UseRouteIdsAndDedicatedFormContracts()
    {
        var actions = OwnerActions();
        foreach (var action in actions)
        {
            foreach (var id in action.Parameters.Where(parameter => parameter.Name == "id"))
            {
                Assert.Equal(Microsoft.AspNetCore.Mvc.ModelBinding.BindingSource.Path, id.BindingInfo!.BindingSource);
            }
            foreach (var input in action.Parameters.Where(parameter => parameter.Name == "input"))
            {
                Assert.Contains(input.ParameterType, new[] { typeof(ListingCreateViewModel), typeof(ListingFormViewModel) });
                Assert.Equal("", input.BindingInfo!.BinderModelName);
                Assert.Equal(Microsoft.AspNetCore.Mvc.ModelBinding.BindingSource.Form, input.BindingInfo.BindingSource);
            }
        }
        Assert.All(actions.Where(action => action.ActionName is "Publish" or "Archive"),
            action => Assert.DoesNotContain(action.Parameters, parameter => typeof(ListingFormViewModel).IsAssignableFrom(parameter.ParameterType)));
        Assert.DoesNotContain(typeof(ListingFormViewModel).GetProperties(), property => property.Name is "OwnerId" or "ListingId" or "Status"
            or "CreatedAtUtc" or "UpdatedAtUtc" or "PublishedAtUtc" or "Images" or "AvailabilityWindows");
    }

    /// <summary>
    /// Discovers the real MVC owner actions without starting the web application.
    /// </summary>
    private ControllerActionDescriptor[] OwnerActions() => mvc.Services.GetRequiredService<IActionDescriptorCollectionProvider>()
        .ActionDescriptors.Items.OfType<ControllerActionDescriptor>().Where(action => action.ControllerTypeInfo.AsType() == typeof(MyListingsController)).ToArray();
}
