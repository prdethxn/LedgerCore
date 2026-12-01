using Microsoft.EntityFrameworkCore;
using LedgerCoreAPI.Data;
using LedgerCoreAPI.Endpoints;

var builder = WebApplication.CreateBuilder(args);

// Pull DB conneciton string from json & register DB
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection") 
?? throw new InvalidOperationException("DB Connection string 'DefaultConnection' not found.");

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(connectionString));


//expose endpoint for health check
builder.Services.AddHealthChecks()
     .AddDbContextCheck<AppDbContext>(name: "database");


var app = builder.Build();

// Recreaye seeder datasets via dotnet run --seed
if (args.Contains("seed")){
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
