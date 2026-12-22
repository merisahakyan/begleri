using KombologiaCatalog.Models;

namespace KombologiaCatalog.Services;

public sealed class TranslationWarmupService(IServiceScopeFactory scopeFactory, ILogger<TranslationWarmupService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(48);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(10);

    private TimeSpan nextDelay = Interval;

    // Hosted services start before the web server begins listening, so awaiting the
    // first warm-up here delays serving requests until the cache is filled.
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        nextDelay = await RunOnceAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(nextDelay, stoppingToken); }
            catch (OperationCanceledException) { break; }

            nextDelay = await RunOnceAsync(stoppingToken);
        }
    }

    private async Task<TimeSpan> RunOnceAsync(CancellationToken ct)
    {
        try
        {
            await WarmAsync(ct);
            return Interval;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Translation warm-up failed; retrying in {Delay}", RetryDelay);
            return RetryDelay;
        }
    }

    private async Task WarmAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var scraper = scope.ServiceProvider.GetRequiredService<KombologiaScraper>();
        var translator = scope.ServiceProvider.GetRequiredService<IProductTranslationService>();

        var models = (await scraper.GetModelsAsync(ct)).Where(m => PriceFilter.IsShown(m.Price)).ToList();
        logger.LogInformation("Translation warm-up started for {Count} models", models.Count);

        var terms = models.Select(m => m.Name).Concat(models.Select(m => m.Category))
            .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (terms.Count > 0) await translator.GetTermTranslationsAsync(terms, ct, refresh: true);

        var details = new List<ProductDetail>();
        foreach (var model in models)
        {
            ct.ThrowIfCancellationRequested();
            var detail = await scraper.GetDetailAsync(model.Slug, ct);
            if (detail is not null) details.Add(detail);
        }

        var translated = await translator.RefreshTranslationsAsync(details, ct);
        logger.LogInformation("Translation warm-up finished; {Translated}/{Total} product(s) translated", translated, details.Count);
    }
}
