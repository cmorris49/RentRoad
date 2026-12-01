using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RentRoad.Hubs;
using RentRoad.Services.Messaging;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Checks protocol bounds, default Identity user routing, narrow RPC exposure and same-origin edge cases.</summary>
public sealed class MessagingRealtimeSecurityTests
{
    /// <summary>Retains framework user identification while bounding input, handshake time and per-connection parallel work.</summary>
    [Fact]
    public void SignalRRegistration_UsesDefaultUserIdAndBoundedHubOptions()
    {
        var services = new ServiceCollection(); services.AddLogging(); services.AddMessagingRealtime(); using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<HubOptions<MessagesHub>>>().Value;
        Assert.False(options.EnableDetailedErrors); Assert.Equal(MessagesHub.MAX_RECEIVE_BYTES, options.MaximumReceiveMessageSize);
        Assert.Equal(1, options.MaximumParallelInvocationsPerClient); Assert.Equal(TimeSpan.FromSeconds(10), options.HandshakeTimeout);
        Assert.IsType<DefaultUserIdProvider>(provider.GetRequiredService<IUserIdProvider>());
        Assert.Equal(ServiceLifetime.Scoped, Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IMessageRealtimeNotifier)).Lifetime);
        Assert.NotNull(typeof(MessagesHub).GetCustomAttribute<AuthorizeAttribute>());
        var rpc = typeof(MessagesHub).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(method => method.GetCustomAttribute<HubMethodNameAttribute>() is not null).ToArray();
        Assert.Equal(new[] { "JoinConversation", "LeaveConversation" }, rpc.Select(method => method.GetCustomAttribute<HubMethodNameAttribute>()!.Name).Order());
        Assert.All(rpc, method => Assert.Equal(typeof(int), Assert.Single(method.GetParameters()).ParameterType));
    }

    /// <summary>Normalizes ports/host casing while rejecting path, credentials, non-web schemes, null and cross-origin variants.</summary>
    [Theory]
    [InlineData("https://example.com", true)]
    [InlineData("https://EXAMPLE.com:443", true)]
    [InlineData("http://example.com", false)]
    [InlineData("https://example.com:444", false)]
    [InlineData("https://other.invalid", false)]
    [InlineData("https://user@example.com", false)]
    [InlineData("https://example.com/path", false)]
    [InlineData("https://example.com?query=1", false)]
    [InlineData("https://example.com#fragment", false)]
    [InlineData("null", false)]
    [InlineData("file:///", false)]
    public async Task OriginGuard_HandlesOriginComponents(string origin, bool permitted)
    {
        var context = Context(); context.Request.Headers.Origin = origin; var nextCalled = false;
        await new MessagingHubOriginMiddleware(_ => { nextCalled = true; return Task.CompletedTask; }).InvokeAsync(context);
        Assert.Equal(permitted, nextCalled); Assert.Equal(permitted ? 200 : 403, context.Response.StatusCode);
    }

    /// <summary>Rejects multiple browser origins but allows authenticated native clients to omit Origin and leaves other routes untouched.</summary>
    [Fact]
    public async Task OriginGuard_IsNarrowlyScopedAndRejectsMultipleOrigins()
    {
        var multiple = Context(); multiple.Request.Headers.Origin = new[] { "https://example.com", "https://example.com" };
        await new MessagingHubOriginMiddleware(_ => throw new InvalidOperationException()).InvokeAsync(multiple);
        Assert.Equal(403, multiple.Response.StatusCode);
        foreach (var path in new[] { "/hubs/messages/negotiate", "/rentals/mine", "/hubs/messages-other" })
        {
            var context = Context(); context.Request.Path = path;
            if (path != "/hubs/messages/negotiate") context.Request.Headers.Origin = "https://unrelated.invalid";
            var passed = false; await new MessagingHubOriginMiddleware(_ => { passed = true; return Task.CompletedTask; }).InvokeAsync(context);
            Assert.True(passed);
        }
    }

    /// <summary>Creates a request with one fixed test-only HTTPS origin and the production hub route.</summary>
    private static DefaultHttpContext Context()
    {
        var context = new DefaultHttpContext(); context.Request.Scheme = "https"; context.Request.Host = new HostString("example.com", 443);
        context.Request.Path = "/hubs/messages/negotiate";
        return context;
    }
}
