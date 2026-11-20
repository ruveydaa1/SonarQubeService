
using SonarQubeService.Application.Interfaces;
using SonarQubeService.Infrastructure.SonarQube;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddOpenApi();

builder.Services.AddHttpClient();
builder.Services.AddScoped<ISonarQubeService, SonarQubeScanService>();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

// Internal API Key protection
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api/sonarqube/scan"))
    {
        var configuredApiKey =
            app.Configuration["InternalApiKey"];

        var requestApiKey =
            context.Request.Headers["X-Internal-Api-Key"].FirstOrDefault();

        if (string.IsNullOrWhiteSpace(configuredApiKey) ||
            requestApiKey != configuredApiKey)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;

            await context.Response.WriteAsync(
                "Unauthorized: Invalid or missing API key.");

            return;
        }
    }

    await next();
});

app.UseAuthorization();

app.MapControllers();

app.Run();
