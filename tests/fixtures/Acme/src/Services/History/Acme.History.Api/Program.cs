var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
app.MapGet("/api/history/{id}", (Guid id) => Results.Ok());
app.Run();
