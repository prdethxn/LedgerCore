using Microsoft.EntityFrameworkCore;
using LedgerCoreAPI.Data;
using LedgerCoreAPI.Endpoints;
using LedgerCoreAPI.Exceptions;
using Microsoft.AspNetCore.Diagnostics;
using LedgerCoreAPI.Strategies;
using Scalar.AspNetCore;


var builder = WebApplication.CreateBuilder(args);

// Pull DB connection string from json & register DB
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
?? throw new InvalidOperationException("DB Connection string 'DefaultConnection' not found.");

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(connectionString));


//expose endpoint for health check
builder.Services.AddHealthChecks()
     .AddDbContextCheck<AppDbContext>(name: "database");

//Select concurrency strategy via configuration
// Choose concurrency strategy via configuration ("Pessimistic" or "Optimistic"). We bind the strategy to the interface.
var concurrencyMode = builder.Configuration["ConcurrencyStrategy"] ?? "Pessimistic";

if (concurrencyMode.Equals("Optimistic", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddSingleton<IStockConcurrencyStrategy, OptimisticStockStrategy>();
}
else if (concurrencyMode.Equals("Pessimistic", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddSingleton<IStockConcurrencyStrategy, PessimisticStockStrategy>();
}
else
{
    throw new InvalidOperationException($"Unknown ConcurrencyStrategy '{concurrencyMode}'. Use 'Pessimistic' or 'Optimistic'.");
}

builder.Services.AddOpenApi(); //Register openAPI
var app = builder.Build();

//Map OpenAPI JSON and Scalar UI routes
app.MapOpenApi();
app.MapScalarApiReference(options =>
{
    options.WithTitle("LedgerCore Inventory API")
           .WithTheme(ScalarTheme.Kepler);
});


//Map domain failures to HTTP status codes here
app.UseExceptionHandler(errorApp =>
{
    errorApp.Run(async context =>
    {
        var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;

        var (statusCode, errorMessage) = exception switch
        {
            InvalidInputException ex => (StatusCodes.Status422UnprocessableEntity, ex.Message),
            ResourceNotFoundException ex => (StatusCodes.Status404NotFound, ex.Message),
            InsufficientStockException ex => (StatusCodes.Status409Conflict, ex.Message),
            BadHttpRequestException ex => (StatusCodes.Status422UnprocessableEntity, ex.Message),
            _ => (StatusCodes.Status500InternalServerError, "Unexpected error occurred.")
        };
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(new { error = errorMessage });
    });

});


// Recreate seeder datasets via dotnet run --seed
if (args.Contains("seed"))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

    Console.WriteLine("Seeindg 1K SKUs across 5 locations into stock_levels...");
    await DbSeeder.SeedAsync(db);

    Console.WriteLine("Bulk inserting 1M rows into movements...");
    await DbSeeder.BulkInsertAsync(db);

    Console.WriteLine("Seeding Completed!");
    return;
}



app.MapHealthChecks("/health");
app.MapStockEndpoints();

app.Run();
public partial class Program { } //let web app factory in testing access the API.
