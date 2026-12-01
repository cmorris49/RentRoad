using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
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
/// Executes image endpoint authorization/anti-forgery filters and verifies narrow route/form binding surfaces.
/// </summary>
public sealed class ListingImageMvcSecurityTests : IDisposable
{
    private readonly OwnerMvcTestContext mvc = new();

    /// <summary>
    /// Releases ephemeral framework state without writing protection keys or loading secrets.
    /// </summary>
    public void Dispose() => mvc.Dispose();

    /// <summary>
    /// Verifies all owner image routes challenge anonymous requests while the delivery route delegates anonymous access to its service.
    /// </summary>
    [Fact]
    public async Task ImageRoutes_RequireOwnerAuthenticationAndAllowPublicDeliveryChecks()
    {
        var owner = Actions(typeof(ListingImagesController));
        Assert.Equal(5, owner.Length);
        foreach (var action in owner)
        {
            Assert.StartsWith("my/listings/{listingId:int}/images", action.AttributeRouteInfo!.Template);
            Assert.Empty(action.EndpointMetadata.OfType<IAllowAnonymous>());
            var policy = await AuthorizationPolicy.CombineAsync(mvc.Services.GetRequiredService<IAuthorizationPolicyProvider>(),
                action.EndpointMetadata.OfType<IAuthorizeData>());
            Assert.NotNull(policy);
            var filter = new AuthorizeFilter(policy!);
            var anonymous = mvc.HttpContext(new ClaimsPrincipal(new ClaimsIdentity()));
            var denied = new AuthorizationFilterContext(new ActionContext(anonymous, new RouteData(), action), new List<IFilterMetadata> { filter });
            await filter.OnAuthorizationAsync(denied);
            Assert.IsType<ChallengeResult>(denied.Result);
            var allowed = new AuthorizationFilterContext(new ActionContext(mvc.HttpContext(), new RouteData(), action), new List<IFilterMetadata> { filter });
            await filter.OnAuthorizationAsync(allowed);
            Assert.Null(allowed.Result);
        }
        var delivery = Assert.Single(Actions(typeof(ListingImageContentController)));
        Assert.Equal("listings/{listingId:int}/images/{imageId:int}", delivery.AttributeRouteInfo!.Template);
        Assert.Single(delivery.EndpointMetadata.OfType<IAllowAnonymous>());
        Assert.Equal("GET", Assert.Single(Assert.Single(delivery.ActionConstraints!.OfType<HttpMethodActionConstraint>()).HttpMethods));
    }

    /// <summary>
    /// Verifies every image-modification POST executes real anti-forgery validation, including user-bound tokens.
    /// </summary>
    [Theory]
    [InlineData("Missing")]
    [InlineData("Tampered")]
    [InlineData("DifferentUser")]
    [InlineData("Valid")]
    public async Task ImagePosts_EnforceAntiForgeryTokens(string scenario)
    {
        var posts = Actions(typeof(ListingImagesController)).Where(action => action.ActionConstraints!.OfType<HttpMethodActionConstraint>()
            .Any(constraint => constraint.HttpMethods.Contains("POST"))).ToArray();
        Assert.Equal(4, posts.Length);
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
                context.Request.Form = new Microsoft.AspNetCore.Http.FormCollection(new Dictionary<string, StringValues>
                    { [options.FormFieldName] = scenario == "Tampered" ? "invalid-token" : tokens.RequestToken });
            }
            var filtered = new AuthorizationFilterContext(new ActionContext(context, new RouteData(), action), new List<IFilterMetadata> { filter });

            await filter.OnAuthorizationAsync(filtered);

            if (scenario == "Valid") Assert.Null(filtered.Result);
            else Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeActionResult>(filtered.Result).StatusCode);
        }
    }

    /// <summary>
    /// Verifies IDs come only from routes and request inputs expose no entity/storage/ownership binding fields.
    /// </summary>
    [Fact]
    public void ImageRoutes_BindOnlyIdsAndDedicatedInputs()
    {
        foreach (var action in Actions(typeof(ListingImagesController)).Concat(Actions(typeof(ListingImageContentController))))
        {
            foreach (var id in action.Parameters.Where(parameter => parameter.Name is "listingId" or "imageId"))
            {
                Assert.Equal(Microsoft.AspNetCore.Mvc.ModelBinding.BindingSource.Path, id.BindingInfo!.BindingSource);
            }
            foreach (var input in action.Parameters.Where(parameter => parameter.Name == "input"))
            {
                Assert.Equal("", input.BindingInfo!.BinderModelName);
                Assert.Equal(Microsoft.AspNetCore.Mvc.ModelBinding.BindingSource.Form, input.BindingInfo.BindingSource);
            }
        }
        Assert.Equal(new[] { "AltText", "File" }, typeof(ListingImageUploadViewModel).GetProperties().Select(property => property.Name).OrderBy(name => name));
        Assert.Equal("ImageIds", Assert.Single(typeof(ListingImageOrderViewModel).GetProperties()).Name);
    }

    /// <summary>
    /// Reads real MVC descriptors without starting routing listeners or the application entry point.
    /// </summary>
    private ControllerActionDescriptor[] Actions(Type controller) => mvc.Services.GetRequiredService<IActionDescriptorCollectionProvider>()
        .ActionDescriptors.Items.OfType<ControllerActionDescriptor>().Where(action => action.ControllerTypeInfo.AsType() == controller).ToArray();
}
