# Kombologia Catalog (Blazor + .NET 8)

A small Blazor Server interactive application with one public backend endpoint:

- `GET /api/models` — scrapes product names, images, product URLs and category labels from `https://www.kombologia.com/shop/`.
- No authentication or authorization is configured.
- The UI displays image cards, search and category filtering. Prices are not parsed or displayed.

## Run

Requires the .NET 8 SDK.

```bash
dotnet restore
dotnet run
```

Open the local URL printed by ASP.NET Core. The API can also be opened directly at `/api/models`.

## Notes

- The scraper caches results for 10 minutes to avoid repeatedly requesting the source site. The first request after cache expiry performs the scrape.
- It attempts the WooCommerce-style `/shop/page/{n}/` pages (up to 30) and extracts standard product card markup. Kombologia currently exposes a “Load more products” control; if its implementation loads products through a custom AJAX endpoint rather than normal pagination, that endpoint may need to be added to `KombologiaScraper` to guarantee that every item is collected.
- The source site can change its HTML at any time. If product cards stop appearing, update the CSS selectors in `ParseProducts`.
- Use this only in accordance with the source website's terms and applicable image/content rights. Images are hotlinked from the source site and are not copied.
