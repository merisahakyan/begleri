using AngleSharp;
using AngleSharp.Dom;
using KombologiaCatalog.Models;
using Microsoft.Extensions.Caching.Memory;

namespace KombologiaCatalog.Services;

/// <summary>
/// The shop's "Load more products" button (Basel theme) is an anchor whose href points to the next
/// page (e.g. /shop/page/2/). The theme JS performs an XHR GET to that href, extracts the
/// product-grid-item elements from the returned HTML and reads the next button href from the
/// same response. When the response has no button, everything is loaded. This class reproduces that.
/// </summary>
public sealed class KombologiaScraper(HttpClient http, IMemoryCache cache, ILogger<KombologiaScraper> logger)
{
    private const string BaseUrl = "https://www.kombologia.com/";
    private const string ShopUrl = BaseUrl + "shop/";
    private const int SafetyMaxPages = 500;
    private const string CacheKey = "kombologia-products";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);

    public async Task<ProductDetail?> GetDetailAsync(string slug, CancellationToken ct)
    {
        var key = "kombologia-detail-" + slug;
        if (cache.TryGetValue(key, out ProductDetail? cached) && cached is not null) return cached;

        string html;
        try
        {
            using var response = await http.GetAsync($"{BaseUrl}product/{Uri.EscapeDataString(slug)}/", ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Product page {Slug} returned {Status}", slug, (int)response.StatusCode);
                return null;
            }
            html = await response.Content.ReadAsStringAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not retrieve product page {Slug}", slug);
            return null;
        }

        var document = await BrowsingContext.New(Configuration.Default).OpenAsync(req => req.Content(html), ct);
        var name = document.QuerySelector("h1.product_title, h1.entry-title, h1")?.TextContent.Trim();
        var images = new List<string>();
        foreach (var img in document.QuerySelectorAll(".woocommerce-product-gallery__image img"))
        {
            var url = img.GetAttribute("data-large_image")
                ?? LargestFromSrcSet(img.GetAttribute("srcset"))
                ?? img.GetAttribute("data-src")
                ?? img.GetAttribute("src");
            if (string.IsNullOrWhiteSpace(url)) continue;
            url = MakeAbsolute(url);
            if (!images.Contains(url, StringComparer.OrdinalIgnoreCase)) images.Add(url);
        }

        if (string.IsNullOrWhiteSpace(name) || images.Count == 0) return null;
        var shortDescription = ExtractText(document.QuerySelector(".woocommerce-product-details__short-description"));
        var description = ExtractText(document.QuerySelector("#tab-description, .woocommerce-Tabs-panel--description"));
        var detail = new ProductDetail(System.Net.WebUtility.HtmlDecode(name), images, shortDescription, description);
        cache.Set(key, detail, CacheDuration);
        logger.LogInformation("Product {Slug}: {Count} images", slug, images.Count);
        return detail;
    }
    private static string? ExtractText(IElement? root)
    {
        if (root is null) return null;
        var parts = root.QuerySelectorAll("p, li")
            .Select(e => string.Join(' ', e.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
            .Where(t => t.Length > 0)
            .ToList();
        if (parts.Count == 0)
        {
            var all = string.Join(' ', root.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return all.Length == 0 ? null : all;
        }
        // Drop the tab's own heading (e.g. "Description") if it was captured as a paragraph.
        return string.Join("\n\n", parts);
    }

    private static readonly SemaphoreSlim Gate = new(1, 1);

    public async Task<IReadOnlyList<ProductModel>> GetModelsAsync(CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(CacheKey, out IReadOnlyList<ProductModel>? cached) && cached is not null)
            return cached;

        await Gate.WaitAsync(cancellationToken);
        try
        {
            if (cache.TryGetValue(CacheKey, out cached) && cached is not null)
                return cached;

            var products = await ScrapeAsync(cancellationToken);
            if (products.Count > 0)
                cache.Set(CacheKey, products, CacheDuration);
            return products;
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task<IReadOnlyList<ProductModel>> ScrapeAsync(CancellationToken ct)
    {
        var context = BrowsingContext.New(Configuration.Default);
        var products = new Dictionary<string, ProductModel>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? url = ShopUrl;
        var page = 0;

        while (url is not null && page < SafetyMaxPages && visited.Add(url))
        {
            ct.ThrowIfCancellationRequested();
            page++;

            string html;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("X-Requested-With", "XMLHttpRequest");
                request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml");
                using var response = await http.SendAsync(request, ct);
                response.EnsureSuccessStatusCode();
                html = await response.Content.ReadAsStringAsync(ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not retrieve page {Page} ({Url})", page, url);
                break;
            }

            if (string.IsNullOrWhiteSpace(html))
            {
                logger.LogWarning("Empty response for page {Page} ({Url})", page, url);
                break;
            }

            var document = await context.OpenAsync(req => req.Content(html), ct);
            var pageProducts = ParseProducts(document);
            var added = 0;
            foreach (var product in pageProducts)
            {
                if (products.TryAdd(product.ProductUrl, product)) added++;
            }

            logger.LogInformation("Kombologia page {Page}: {Found} products found, {Added} new, {Total} total", page, pageProducts.Count, added, products.Count);

            if (pageProducts.Count == 0 || added == 0) break;

            url = GetNextUrl(document);
        }

        logger.LogInformation("Kombologia scrape finished: {Pages} pages, {Total} products", page, products.Count);
        return products.Values.OrderBy(p => p.Name).ToArray();
    }

    private static string? GetNextUrl(IDocument document)
    {
        var href = document.QuerySelector("a.basel-products-load-more")?.GetAttribute("href")
            ?? document.QuerySelector("a.next.page-numbers, link[rel='next']")?.GetAttribute("href");
        return string.IsNullOrWhiteSpace(href) ? null : MakeAbsolute(href);
    }

    private static List<ProductModel> ParseProducts(IDocument document)
    {
        var result = new List<ProductModel>();

        foreach (var card in document.QuerySelectorAll("div.product-grid-item"))
        {
            var link = card.QuerySelector("h3.product-title a, .product-element-top a");
            var image = card.QuerySelector(".product-element-top img, img");
            var name = card.QuerySelector("h3.product-title")?.TextContent.Trim();
            name = string.IsNullOrWhiteSpace(name) ? image?.GetAttribute("alt")?.Trim() : name;
            var href = link?.GetAttribute("href");
            var imageUrl = LargestFromSrcSet(image?.GetAttribute("srcset"))
                ?? LargestFromSrcSet(image?.GetAttribute("data-srcset"))
                ?? image?.GetAttribute("data-src")
                ?? image?.GetAttribute("data-lazy-src")
                ?? image?.GetAttribute("src");

            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(href) || string.IsNullOrWhiteSpace(imageUrl))
                continue;

            result.Add(new ProductModel(
                System.Net.WebUtility.HtmlDecode(name),
                MakeAbsolute(imageUrl),
                MakeAbsolute(href),
                GetCategory(card, name),
                GetPrice(card)));
        }
        return result;
    }

    private static string? LargestFromSrcSet(string? srcset)
    {
        if (string.IsNullOrWhiteSpace(srcset)) return null;
        string? best = null;
        double bestWidth = -1;
        foreach (var part in srcset.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var tokens = part.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0) continue;
            var width = 0d;
            if (tokens.Length > 1 && double.TryParse(tokens[1].TrimEnd('w', 'x'), System.Globalization.CultureInfo.InvariantCulture, out var w))
                width = w;
            if (width > bestWidth) { bestWidth = width; best = tokens[0]; }
        }
        return best;
    }

    private static string GetCategory(IElement card, string name)
    {
        var classes = card.ClassList;
        if (classes.Contains("product_cat-komboloi")) return "Komboloi";
        if (classes.Contains("product_cat-begleri")) return "Begleri";
        if (classes.Contains("product_cat-rosary")) return "Rosary";
        return GuessCategory(name);
    }

    private static string? GetPrice(IElement card)
    {
        var node = card.QuerySelector("span.price ins") ?? card.QuerySelector("span.price");
        var text = node is null ? null : string.Join(' ', node.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static string GuessCategory(string name)
    {
        if (name.Contains("begleri", StringComparison.OrdinalIgnoreCase)) return "Begleri";
        if (name.Contains("rosary", StringComparison.OrdinalIgnoreCase)) return "Rosary";
        return "Komboloi";
    }

    private static string MakeAbsolute(string url) => Uri.TryCreate(url, UriKind.Absolute, out var absolute)
        ? absolute.ToString()
        : new Uri(new Uri(BaseUrl), url).ToString();
}
