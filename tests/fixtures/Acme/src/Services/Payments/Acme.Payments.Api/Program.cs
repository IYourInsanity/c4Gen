var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
app.MapPost("/api/payments", () => Results.Accepted());
app.Run();
