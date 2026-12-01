using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Preserves the private navigation, settings and status-page fixture lifecycle.
/// </summary>
public abstract class ApplicationShellTestBase : IAsyncLifetime
{
    protected readonly PublicPagesHost host = new()
    {
        ConfigureApplication = app =>
        {
            app.MapGet("/__status/{code:int}", (int code) => Results.StatusCode(code));
            app.MapGet("/__throw", () => Task.FromException<IResult>(new InvalidOperationException("Isolated failure.")));
            app.MapGet("/__json-missing", () => Results.Json(new { missing = true }, statusCode: 404));
        }
    };
    protected HttpClient owner = null!;

    /// <summary>
    /// Starts only the private MVC fixture and synthetic authenticated client.
    /// </summary>
    /// <returns>A task representing fixture initialization.</returns>
    public async Task InitializeAsync()
    {
        await host.InitializeAsync();
        owner = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = host.Client.BaseAddress
        };
        owner.DefaultRequestHeaders.Add("X-Test-Owner", "true");
    }

    /// <summary>
    /// Releases the private client and database host.
    /// </summary>
    /// <returns>A task representing fixture disposal.</returns>
    public async Task DisposeAsync()
    {
        owner.Dispose();
        await host.DisposeAsync();
    }

}
