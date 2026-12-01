using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RentRoad.Data;
using RentRoad.Controllers;
using RentRoad.Localization;
using RentRoad.Middleware;
using RentRoad.Models;
using RentRoad.Services.Messaging;
using RentRoad.ViewModels.Messaging;

namespace RentRoad.Tests;

/// <summary>Runs the real SignalR server with Identity cookies, ephemeral keys and a private file database, never production Program or Azure.</summary>
internal sealed class MessagingRealtimeHost : IAsyncDisposable
{
    private readonly string path;
    private readonly MessagingTestDatabase seed;
    public WebApplication Application { get; }
    public Uri Address { get; private set; } = null!;

    /// <summary>Retains only the private app, database owner and exact cleanup path.</summary>
    private MessagingRealtimeHost(string path, MessagingTestDatabase seed, WebApplication application)
    {
        this.path = path;
        this.seed = seed;
        Application = application;
    }

    /// <summary>Builds an isolated HTTP/WebSocket server using the production hub registration, authorization and origin guard.</summary>
    public static async Task<MessagingRealtimeHost> StartAsync(bool includeMvc = false, Action<IServiceCollection>? configure = null, bool renderViews = false)
    {
        var path = Path.Combine(Path.GetTempPath(), "rentroad-signalr-" + Guid.NewGuid().ToString("N") + ".db");
        var seed = await MessagingTestDatabase.OpenAsync(path);
        await seed.Context.Users.ExecuteUpdateAsync(setters => setters.SetProperty(user => user.UserName, user => user.Id));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(IMessagingService).Assembly.GetName().Name,
            ContentRootPath = ProjectRoot(),
            EnvironmentName = "Testing"
        });
        builder.Logging.SetMinimumLevel(LogLevel.Critical);
        builder.WebHost.UseUrls("http://127.0.0.1:0").UseStaticWebAssets();
        builder.Services.AddScoped(_ => OpenConnection(path));
        builder.Services.AddScoped<ApplicationDbContext>(provider => new ListingTestDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(provider.GetRequiredService<SqliteConnection>()).Options));
        builder.Services.AddDefaultIdentity<ApplicationUser>(options => options.SignIn.RequireConfirmedAccount = false)
            .AddEntityFrameworkStores<ApplicationDbContext>();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<RentRoad.Services.Recommendations.IListingRecommendationService, EmptyRecommendationServiceStub>();
        builder.Services.AddScoped<IMessagingService, MessagingService>();
        builder.Services.AddMessagingRealtime();
        if (includeMvc)
        {
            builder.Services.AddControllersWithViews(options => { if (!renderViews) options.Filters.Add(new InspectMessagingViews()); })
                .AddApplicationPart(typeof(MessagesController).Assembly).AddRentRoadLocalization();
        }
        if (renderViews)
        {
            builder.Services.AddScoped<RentRoad.Services.Listings.IListingImageService, ListingImageServiceStub>();
            builder.Services.AddScoped<RentRoad.Services.Listings.IListingService, RentRoad.Services.Listings.ListingService>();
            builder.Services.AddScoped<RentRoad.Services.Rentals.IRentalManagementReadService, RentRoad.Services.Rentals.RentalManagementReadService>();
            builder.Services.AddScoped<RentRoad.Services.Rentals.IRentalRequestService, RentRoad.Services.Rentals.RentalRequestService>();
            builder.Services.ConfigureApplicationCookie(options => options.Cookie.Name = "RentRoad.Isolated.Identity." + Path.GetFileNameWithoutExtension(path));
            builder.Services.AddAntiforgery(options => options.Cookie.Name = "RentRoad.Isolated.Antiforgery." + Path.GetFileNameWithoutExtension(path));
        }
        configure?.Invoke(builder.Services);
        var application = builder.Build();
        if (includeMvc) application.UsePathBase("/demo");
        if (renderViews) application.UseStaticFiles();
        if (renderViews) application.UseRentRoadNotFoundPages();
        application.UseRouting();
        application.UseMiddleware<MessagingHubOriginMiddleware>();
        application.UseAuthentication();
        application.UseAuthorization();
        application.MapMessagesHub();
        application.MapPost("/__isolated/login/{actor}", LoginAsync);
        if (includeMvc)
        {
            application.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");
            application.MapGet("/__isolated/antiforgery", AntiforgeryTokens).RequireAuthorization();
            if (renderViews)
            {
                application.MapRazorPages();
                application.MapGet("/__isolated/browser-login/{actor}", BrowserLoginAsync);
            }
        }
        var host = new MessagingRealtimeHost(path, seed, application);
        await application.StartAsync();
        host.Address = new Uri(application.Urls.Single());
        return host;
    }

    /// <summary>Finds compiled application assets without reading production configuration or User Secrets.</summary>
    private static string ProjectRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "RentRoad.csproj"))) directory = directory.Parent;
        return directory!.FullName;
    }

    /// <summary>Allows manual browser checks solely inside the explicitly enabled disposable rendered-View fixture.</summary>
    private static async Task<IResult> BrowserLoginAsync(string actor, UserManager<ApplicationUser> users, SignInManager<ApplicationUser> signIn)
    {
        var result = await LoginAsync(actor, users, signIn, null);
        return result is IStatusCodeHttpResult { StatusCode: StatusCodes.Status204NoContent } ? Results.Redirect("/messages/1") : result;
    }

    /// <summary>Issues an actual Identity cookie solely through a test-only local endpoint and a private browser-like cookie jar.</summary>
    public async Task<RealtimeAccount> AccountAsync(string actor, int? lifetimeSeconds = null)
    {
        var cookies = new CookieContainer();
        var client = new HttpClient(new HttpClientHandler { CookieContainer = cookies, AllowAutoRedirect = false }) { BaseAddress = Address };
        var response = await client.PostAsync("/__isolated/login/" + actor + (lifetimeSeconds.HasValue ? "?lifetimeSeconds=" + lifetimeSeconds.Value : ""), null);
        response.EnsureSuccessStatusCode();
        return new(client, cookies, Address);
    }

    /// <summary>Calls the real save service without notifying, allowing tests to prove persistence precedes dispatch.</summary>
    public async Task<MessagingResult<MessageItem>> SaveAsync(string actor, MessageSend submission, int conversationId = 1)
    {
        using var scope = Application.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IMessagingService>().SendAsync(conversationId, MessagingTestDatabase.User(actor), submission);
    }

    /// <summary>Invokes the same explicit post-commit notification boundary intended for Task 8E.</summary>
    public async Task<MessageRealtimeNotificationStatus> NotifyAsync(string actor, MessagingResult<MessageItem> saved)
    {
        using var scope = Application.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IMessageRealtimeNotifier>().NotifyMessageSavedAsync(MessagingTestDatabase.User(actor), saved);
    }

    /// <summary>Retrieves authoritative scoped history through a new request-like service scope.</summary>
    public async Task<MessagingResult<MessageHistoryPage>> HistoryAsync(string actor, MessageHistoryParameters? page = null)
    {
        using var scope = Application.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IMessagingService>().GetHistoryAsync(1, MessagingTestDatabase.User(actor), page);
    }

    /// <summary>Retains historical listing status only inside the disposable fixture.</summary>
    public Task ArchiveListingAsync(int listingId = 1) => seed.Context.Listings.Where(listing => listing.ListingId == listingId)
        .ExecuteUpdateAsync(setters => setters.SetProperty(listing => listing.Status, RentRoad.Models.Enums.ListingStatus.Archived));

    /// <summary>Creates fictional rental history solely for messaging shortcut verification in this fixture's private database.</summary>
    public async Task AddRentalAsync(int id, int listingId = 1, string renterId = "renter-a")
    {
        seed.Context.RentalRequests.Add(new RentalRequest
        {
            RentalRequestId = id, ListingId = listingId, RenterId = renterId,
            StartDate = new(2026, 12, 10), EndDate = new(2026, 12, 12),
            DailyPriceAtRequestCents = 1200, TotalPriceCents = 2400,
            CreatedAtUtc = DateTime.UnixEpoch, Status = RentRoad.Models.Enums.RentalStatus.Pending
        });
        await seed.Context.SaveChangesAsync();
        seed.Context.ChangeTracker.Clear();
    }

    /// <summary>Creates retained fixture-only pairs to exercise the production per-connection subscription bound.</summary>
    public async Task<int[]> AddConversationsAsync(int count)
    {
        var conversations = Enumerable.Range(0, count).Select(_ => new Conversation
        {
            Listing = new Listing { OwnerId = "owner" }, RenterId = "renter-a", CreatedAtUtc = DateTime.UnixEpoch
        }).ToArray();
        seed.Context.Conversations.AddRange(conversations);
        await seed.Context.SaveChangesAsync();
        seed.Context.ChangeTracker.Clear();
        return conversations.Select(conversation => conversation.ConversationId).ToArray();
    }

    /// <summary>Opens an independently owned scoped SQLite connection with the existing model-adapter collation.</summary>
    private static SqliteConnection OpenConnection(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true, DefaultTimeout = 10, Pooling = false }.ToString());
        connection.Open();
        connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
        return connection;
    }

    /// <summary>Signs in only an existing allowlisted fixture account; this endpoint exists exclusively in ignored test code.</summary>
    private static async Task<IResult> LoginAsync(string actor, UserManager<ApplicationUser> users, SignInManager<ApplicationUser> signIn, int? lifetimeSeconds)
    {
        if (actor is not ("owner" or "other-owner" or "renter-a" or "renter-b" or "outsider")) return Results.NotFound();
        var user = await users.FindByIdAsync(actor);
        if (user is null) return Results.NotFound();
        await signIn.SignInAsync(user, new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddSeconds(lifetimeSeconds ?? 3600) });
        return Results.NoContent();
    }

    /// <summary>Issues the real user-bound request token and cookie exclusively inside the ignored test host.</summary>
    private static IResult AntiforgeryTokens(HttpContext context, IAntiforgery antiforgery)
    {
        var tokens = antiforgery.GetAndStoreTokens(context);
        return Results.Json(new { token = tokens.RequestToken, headerName = tokens.HeaderName, fieldName = tokens.FormFieldName });
    }

    /// <summary>Inspects prepared page models in tests without creating product placeholder Razor Views.</summary>
    private sealed class InspectMessagingViews : IAsyncResultFilter
    {
        /// <summary>Serializes only messaging page ViewResults inside this isolated host; the production MVC pipeline is unchanged.</summary>
        public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
        {
            if (context.Result is ViewResult view && view.Model is MessagingInboxViewModel or ConversationViewModel)
                context.Result = new JsonResult(new { view = view.ViewName, model = view.Model });
            await next();
        }
    }

    /// <summary>Stops all server resources and deletes only this fixture's private database and journal files.</summary>
    public async ValueTask DisposeAsync()
    {
        await Application.DisposeAsync();
        await seed.DisposeAsync();
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix);
    }
}

/// <summary>Owns one fixture account's real Identity cookie jar and independent SignalR connections.</summary>
internal sealed class RealtimeAccount(HttpClient client, CookieContainer cookies, Uri address) : IDisposable
{
    public HttpClient Client => client;

    /// <summary>Connects another browser-tab-like socket with the same authenticated account cookies.</summary>
    public Task<MessagingProtocolClient> ConnectAsync() => MessagingProtocolClient.ConnectAsync(client, cookies, address);

    /// <summary>Releases this account's HTTP handler and cookie transport resources.</summary>
    public void Dispose() => client.Dispose();
}
