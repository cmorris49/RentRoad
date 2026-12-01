using RentRoad.Tests;

var fixture = new RentalWorkflowFixture(browserControls: true);
await fixture.InitializeAsync();
Console.WriteLine("PRIVATE_PREVIEW=" + fixture.Address);
try { await fixture.Application.WaitForShutdownAsync(); }
finally { await fixture.DisposeAsync(); }
