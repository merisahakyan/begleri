using KombologiaCatalog.Components;
using KombologiaCatalog.Services;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("/etc/begleri/secrets.json", optional: true, reloadOnChange: true);
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddScoped(sp => new HttpClient { BaseAddress = new Uri(sp.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().BaseUri) });
builder.Services.AddMemoryCache();
builder.Services.Configure<OpenAiOptions>(builder.Configuration.GetSection("OpenAI"));
builder.Services.AddScoped<LanguageState>();
builder.Services.AddHttpClient<IProductTranslationService, OpenAiProductTranslationService>(client => client.Timeout = TimeSpan.FromSeconds(90));
builder.Services.AddHostedService<TranslationWarmupService>();
builder.Services.AddHttpClient<KombologiaScraper>(client =>
{
    client.BaseAddress = new Uri("https://www.kombologia.com/");
    client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");
    client.Timeout = TimeSpan.FromSeconds(30);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate });

var app = builder.Build();
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}
app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseAntiforgery();

// The only backend API endpoint. No authorization is configured.
app.MapGet("/api/models", async (KombologiaScraper scraper, CancellationToken ct) =>
{
    var models = await scraper.GetModelsAsync(ct);
    return Results.Ok(models);
});

app.MapGet("/api/models/{slug}", async (string slug, KombologiaScraper scraper, CancellationToken ct) =>
{
    if (!System.Text.RegularExpressions.Regex.IsMatch(slug, "^[a-zA-Z0-9-_%]+$")) return Results.NotFound();
    var detail = await scraper.GetDetailAsync(slug, ct);
    return detail is null ? Results.NotFound() : Results.Ok(detail);
});

app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.Run();
