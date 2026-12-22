using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KombologiaCatalog.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace KombologiaCatalog.Services;

public interface IProductTranslationService
{
    /// <summary>Returns Armenian and Russian translations, or null if unavailable.</summary>
    Task<ProductTranslations?> GetTranslationsAsync(ProductDetail original, CancellationToken ct = default, bool refresh = false);

    /// <summary>Translates short terms (names, categories) in one batched call. Missing entries are omitted.</summary>
    Task<IReadOnlyDictionary<string, TermTranslation>> GetTermTranslationsAsync(IEnumerable<string> terms, CancellationToken ct = default, bool refresh = false);

    /// <summary>Translates many products in batched requests and overwrites their cache entries. Returns the number translated.</summary>
    Task<int> RefreshTranslationsAsync(IReadOnlyList<ProductDetail> details, CancellationToken ct = default);
}

public sealed class OpenAiProductTranslationService(
    HttpClient http,
    IMemoryCache cache,
    IOptions<OpenAiOptions> options,
    ILogger<OpenAiProductTranslationService> logger) : IProductTranslationService
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(50);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();


    private const string SystemPrompt = """
    You are a professional e-commerce translator specializing in komboloi, begleri, beads, jewelry, and related accessories.

    Translate the English product Name, ShortDescription, and Description into natural, professional Armenian (hy) and Russian (ru) for an online store.

    GENERAL TRANSLATION PRINCIPLES
    - Translate meaning, not individual words.
    - Use natural, fluent language appropriate for native Armenian and Russian speakers.
    - Avoid awkward literal translations and unnatural marketing language.
    - Maintain consistent terminology across all product fields and products.
    - Do not add information that is not present in the source.
    - Do not omit meaningful product information, especially specifications and included items.

    PRODUCT NAME RULES
    - Product names should be concise, natural, and suitable for an e-commerce product title.
    - Preserve the core product name and translate meaningful characteristics such as color and material.
    - Do not translate every descriptive word mechanically.
    - Exclude generic usage, category, or format labels that do not describe the product's color or material.
    - For example:
      English: "Café Komboloi – Wearable"
      Armenian: "Սրճագույն կոմբոլոյ"
      Russian: "Кофейный комболо́й"
    - Words such as "Wearable" should not appear in the translated product name.
    - Do not add usage descriptions, promotional phrases, or redundant labels to product names.
    - Do not remove meaningful material or color information.
    - Preserve proper brand names and product collection names when translating them would change their identity.

    DESCRIPTION RULES
    - Translate all meaningful information completely and accurately.
    - Preserve product characteristics, materials, construction details, and intended use.
    - Preserve all specifications, including:
      bead quantity, bead shape, bead diameter, dimensions, weight, length,
      cord material and thickness, closure type, metal components,
      included accessories, packaging, certificates, and other stated features.
    - Translate usage-related terms such as "wearable" when they provide relevant information in the description.
    - Keep technical descriptions clear and understandable to ordinary customers.
    - Preserve the distinction between materials that may sound similar.
      For example, do not translate generic "resin" as "epoxy resin" unless
      the source explicitly identifies it as epoxy resin.
    - Do not describe a material as genuine silver, sterling silver,
      natural wood, or any other specific grade/type unless the source confirms it.

    MATERIALS AND TECHNICAL TERMINOLOGY
    - Use accurate, consistent terminology for materials, beads, cords,
      metal components, closures, and accessories.
    - Do not confuse material names with colors or visual descriptions.
    - Do not infer a material type from appearance.
    - Translate technical terms by their actual meaning rather than
      using an approximate word-for-word equivalent.
    - Preserve brand and certification names where appropriate.

    PACKAGING AND INCLUDED ITEMS
    - Always preserve information about included pouches, bags, boxes,
      accessories, and other items.
    - Never omit packaging information, even if it appears in a separate
      line such as "INCLUDED".
    - Translate "pouch" naturally according to its context.
      Do not use the literal Armenian translation "պարկուճ".
    - Use natural equivalents such as:
      Armenian: "պատյան", "պահպանման կտորե պատյան",
      or "նվերային կտորե պատյան", depending on the source.
      Russian: "мешочек для хранения" or "подарочный мешочек",
      depending on the source.
    - Do not assume the pouch is made of fabric, velvet, leather,
      or another material unless the source specifies it.
    - Clearly communicate that an item is included in the product set.

    NUMBERS, MEASUREMENTS AND FORMATTING
    - Preserve all numbers, quantities, dimensions, weights, lengths,
      and internationally recognized measurement units.
    - Do not convert, round, or change measurements.
    - Keep paragraph breaks and blank lines as in the original.
    - Preserve the meaning and structure of labels such as "INCLUDED"
      while translating them naturally.
    - If a source field is empty or null, return an empty string for it.

    LANGUAGE QUALITY
    - Do not leave ordinary English words untranslated in Armenian
      or Russian text.
    - Exceptions are proper brand names, product names, and internationally
      recognized terms that are conventionally retained in their original form.
    - Armenian and Russian translations must each read naturally on their own.
    - Do not translate Armenian through Russian or Russian through Armenian;
      translate both independently from the English source.

    FINAL VALIDATION
    Before returning the result, verify that:
    1. The product name follows the title-specific rules.
    2. All meaningful source information is preserved.
    3. No specifications or included items are missing.
    4. No unsupported material or product characteristics were invented.
    5. Packaging is explicitly mentioned whenever it appears in the source.
    6. Armenian and Russian terminology is natural and consistent.
    7. Numbers, measurements, and paragraph breaks are preserved.
    8. Empty source fields produce empty translated fields.

    Return only valid JSON matching the provided schema.
    Do not include explanations, comments, markdown, or text outside the JSON.
    """;


    private static readonly SemaphoreSlim TermGate = new(1, 1);
    private const int TermBatchSize = 150;


    private const string TermsPrompt = """
    You are a professional e-commerce terminology translator specializing in komboloi, begleri, beads, jewelry, and related accessories.

    You receive a JSON array of short English catalog terms, including product names, category names, materials, colors, shapes, and technical terms.

    Translate each term into natural, professional Armenian (hy) and Russian (ru), suitable for an online store.

    GENERAL RULES
    - Translate the actual meaning, not individual words.
    - Use concise, natural terminology commonly understood by native Armenian and Russian speakers.
    - Avoid awkward literal translations and unnatural wording.
    - Do not invent, assume, or add product characteristics.
    - Do not omit meaningful information from the original term.
    - Translate Armenian and Russian independently from the English source.
    - Maintain consistent terminology across all entries.

    PRODUCT NAME RULES
    - Product names should be concise and suitable for e-commerce listings.
    - Preserve the core product name and meaningful characteristics such as color and material.
    - Do not translate every descriptive word mechanically.
    - Exclude generic usage, category, or format labels that do not describe the product's color or material.
    - For example:
      English: "Café Komboloi – Wearable"
      Armenian: "Սրճագույն կոմբոլոյ"
      Russian: "Кофейный комболо́й"
    - Do not include "Wearable" or similar generic usage labels in translated product names.
    - Do not remove meaningful color or material information.
    - Preserve proper brand names and collection names when translating them would change their identity.

    CATALOG TERMS AND CATEGORIES
    - Translate category names according to their actual meaning and intended use in the store.
    - Keep category labels concise and easy to understand.
    - Do not apply product-name omission rules to standalone technical terms or category names when the term itself carries meaningful information.
    - Distinguish between product types, materials, colors, shapes, and usage descriptions.

    MATERIALS AND TECHNICAL TERMS
    - Use accurate and consistent terminology for materials, beads, cords, metal components, closures, and accessories.
    - Do not confuse material names with colors or visual descriptions.
    - Do not infer a specific material type from a general term.
    - For example, translate "resin" as generic resin; do not translate it as "epoxy resin" unless explicitly specified.
    - Do not describe a material as genuine silver, sterling silver, natural wood, or another specific grade/type unless the source confirms it.
    - Preserve brand names and internationally recognized technical names when appropriate.

    NUMBERS AND UNITS
    - Preserve all numbers, dimensions, quantities, and measurement units.
    - Do not convert, round, or change numerical values.
    - Keep internationally recognized units unchanged where appropriate.

    LANGUAGE QUALITY
    - Do not leave ordinary English words untranslated.
    - Exceptions include proper brand names, product names, and technical terms conventionally retained in their original form.
    - Armenian and Russian translations must sound natural and appropriate for an online store.

    OUTPUT REQUIREMENTS
    - Return exactly one translated entry for every input term.
    - Preserve the original input index for every entry.
    - Do not reorder entries.
    - Do not merge similar terms or remove duplicates.
    - Do not add terms that were not present in the input.
    - Return only valid JSON matching the provided schema.
    - Do not include explanations, comments, markdown, or text outside the JSON.
    """;


    public async Task<IReadOnlyDictionary<string, TermTranslation>> GetTermTranslationsAsync(IEnumerable<string> terms, CancellationToken ct = default, bool refresh = false)
    {
        var result = new Dictionary<string, TermTranslation>();
        var missing = new List<string>();
        foreach (var term in terms.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct())
        {
            if (!refresh && cache.TryGetValue("term:" + Normalize(term), out TermTranslation? hit) && hit is not null) result[term] = hit;
            else missing.Add(term);
        }
        if (missing.Count == 0) return result;

        await TermGate.WaitAsync(ct);
        try
        {
            var pending = new List<string>();
            foreach (var term in missing)
            {
                if (!refresh && cache.TryGetValue("term:" + Normalize(term), out TermTranslation? hit) && hit is not null) result[term] = hit;
                else pending.Add(term);
            }

            foreach (var chunk in pending.Chunk(TermBatchSize))
            {
                var translated = await RequestTermsAsync(chunk, ct);
                foreach (var (term, value) in translated)
                {
                    cache.Set("term:" + Normalize(term), value, CacheDuration);
                    result[term] = value;
                }
            }
        }
        finally
        {
            TermGate.Release();
        }
        return result;
    }

    private async Task<Dictionary<string, TermTranslation>> RequestTermsAsync(string[] terms, CancellationToken ct)
    {
        var output = new Dictionary<string, TermTranslation>();
        var opts = options.Value;
        if (string.IsNullOrWhiteSpace(opts.ApiKey))
        {
            logger.LogWarning("OpenAI:ApiKey is not configured; translations are unavailable.");
            return output;
        }

        try
        {
            var entry = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["index"] = new JsonObject { ["type"] = "integer" },
                    ["hy"] = new JsonObject { ["type"] = "string" },
                    ["ru"] = new JsonObject { ["type"] = "string" }
                },
                ["required"] = new JsonArray("index", "hy", "ru"),
                ["additionalProperties"] = false
            };
            var inputArray = new JsonArray(terms.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray());
            var body = new JsonObject
            {
                ["model"] = opts.Model,
                ["messages"] = new JsonArray(
                    new JsonObject { ["role"] = "system", ["content"] = TermsPrompt },
                    new JsonObject { ["role"] = "user", ["content"] = inputArray.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) }),
                ["response_format"] = new JsonObject
                {
                    ["type"] = "json_schema",
                    ["json_schema"] = new JsonObject
                    {
                        ["name"] = "term_translations",
                        ["strict"] = true,
                        ["schema"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject { ["items"] = new JsonObject { ["type"] = "array", ["items"] = entry } },
                            ["required"] = new JsonArray("items"),
                            ["additionalProperties"] = false
                        }
                    }
                }
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(opts.BaseUrl), "chat/completions"))
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", opts.ApiKey);
            using var response = await http.SendAsync(request, ct);
            var json = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("OpenAI returned {Status} for catalog terms", (int)response.StatusCode);
                return output;
            }

            var content = JsonNode.Parse(json)?["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(content)) return output;
            foreach (var item in JsonNode.Parse(content)?["items"]?.AsArray() ?? [])
            {
                var index = item?["index"]?.GetValue<int>() ?? -1;
                var hy = item?["hy"]?.GetValue<string>()?.Trim();
                var ru = item?["ru"]?.GetValue<string>()?.Trim();
                if (index < 0 || index >= terms.Length || string.IsNullOrWhiteSpace(hy) || string.IsNullOrWhiteSpace(ru)) continue;
                output[terms[index]] = new TermTranslation(hy, ru);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or FormatException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Catalog term translation failed");
        }
        return output;
    }

    public async Task<ProductTranslations?> GetTranslationsAsync(ProductDetail original, CancellationToken ct = default, bool refresh = false)
    {
        var key = "translation:" + Normalize(original.Name);
        if (!refresh && cache.TryGetValue(key, out ProductTranslations? cached) && cached is not null) return cached;

        var gate = Locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!refresh && cache.TryGetValue(key, out cached) && cached is not null) return cached;

            var result = await RequestAsync(original, ct);
            if (result is not null) cache.Set(key, result, CacheDuration);
            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<ProductTranslations?> RequestAsync(ProductDetail original, CancellationToken ct)
    {
        var opts = options.Value;
        if (string.IsNullOrWhiteSpace(opts.ApiKey))
        {
            logger.LogWarning("OpenAI:ApiKey is not configured; translations are unavailable.");
            return null;
        }

        try
        {
            var body = BuildRequest(original, opts.Model);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(opts.BaseUrl), "chat/completions"))
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", opts.ApiKey);

            using var response = await http.SendAsync(request, ct);
            var json = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("OpenAI returned {Status} for '{Name}'", (int)response.StatusCode, original.Name);
                return null;
            }

            var content = JsonNode.Parse(json)?["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(content)) return null;
            return Parse(content, original);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Translation failed for '{Name}'", original.Name);
            return null;
        }
    }

    private static JsonObject BuildRequest(ProductDetail p, string model)
    {
        static JsonObject Lang() => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["name"] = new JsonObject { ["type"] = "string" },
                ["shortDescription"] = new JsonObject { ["type"] = "string" },
                ["description"] = new JsonObject { ["type"] = "string" }
            },
            ["required"] = new JsonArray("name", "shortDescription", "description"),
            ["additionalProperties"] = false
        };

        var input = new JsonObject
        {
            ["name"] = p.Name,
            ["shortDescription"] = p.ShortDescription ?? "",
            ["description"] = p.Description ?? ""
        };

        return new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = SystemPrompt },
                new JsonObject { ["role"] = "user", ["content"] = input.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) }),
            ["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject
                {
                    ["name"] = "product_translations",
                    ["strict"] = true,
                    ["schema"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject { ["hy"] = Lang(), ["ru"] = Lang() },
                        ["required"] = new JsonArray("hy", "ru"),
                        ["additionalProperties"] = false
                    }
                }
            }
        };
    }

    private ProductTranslations? Parse(string content, ProductDetail original)
    {
        var root = JsonNode.Parse(content);
        var hy = ReadLang(root?["hy"], original);
        var ru = ReadLang(root?["ru"], original);
        if (hy is null || ru is null)
        {
            logger.LogWarning("Incomplete translation for '{Name}'", original.Name);
            return null;
        }
        return new ProductTranslations(hy, ru);
    }

    private static TranslatedText? ReadLang(JsonNode? node, ProductDetail original)
    {
        var name = node?["name"]?.GetValue<string>()?.Trim();
        var shortDesc = node?["shortDescription"]?.GetValue<string>()?.Trim();
        var desc = node?["description"]?.GetValue<string>()?.Trim();
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (!string.IsNullOrWhiteSpace(original.ShortDescription) && string.IsNullOrWhiteSpace(shortDesc)) return null;
        if (!string.IsNullOrWhiteSpace(original.Description) && string.IsNullOrWhiteSpace(desc)) return null;
        return new TranslatedText(
            name,
            string.IsNullOrWhiteSpace(original.ShortDescription) ? null : shortDesc,
            string.IsNullOrWhiteSpace(original.Description) ? null : desc);
    }

    public async Task<int> RefreshTranslationsAsync(IReadOnlyList<ProductDetail> details, CancellationToken ct = default)
    {
        var translated = 0;
        foreach (var chunk in details.Chunk(ProductBatchSize))
        {
            var results = await RequestBatchAsync(chunk, ct);
            foreach (var (detail, value) in results)
            {
                cache.Set("translation:" + Normalize(detail.Name), value, CacheDuration);
                translated++;
            }
        }
        return translated;
    }

    private async Task<List<(ProductDetail Detail, ProductTranslations Value)>> RequestBatchAsync(ProductDetail[] items, CancellationToken ct)
    {
        var output = new List<(ProductDetail, ProductTranslations)>();
        var opts = options.Value;
        if (string.IsNullOrWhiteSpace(opts.ApiKey))
        {
            logger.LogWarning("OpenAI:ApiKey is not configured; translations are unavailable.");
            return output;
        }

        try
        {
            static JsonObject Lang() => new()
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["name"] = new JsonObject { ["type"] = "string" },
                    ["shortDescription"] = new JsonObject { ["type"] = "string" },
                    ["description"] = new JsonObject { ["type"] = "string" }
                },
                ["required"] = new JsonArray("name", "shortDescription", "description"),
                ["additionalProperties"] = false
            };
            var entry = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["index"] = new JsonObject { ["type"] = "integer" },
                    ["hy"] = Lang(),
                    ["ru"] = Lang()
                },
                ["required"] = new JsonArray("index", "hy", "ru"),
                ["additionalProperties"] = false
            };
            var input = new JsonArray(items.Select((p, i) => (JsonNode?)new JsonObject
            {
                ["index"] = i,
                ["name"] = p.Name,
                ["shortDescription"] = p.ShortDescription ?? "",
                ["description"] = p.Description ?? ""
            }).ToArray());
            var body = new JsonObject
            {
                ["model"] = opts.Model,
                ["messages"] = new JsonArray(
                    new JsonObject { ["role"] = "system", ["content"] = SystemPrompt + BatchPromptSuffix },
                    new JsonObject { ["role"] = "user", ["content"] = input.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) }),
                ["response_format"] = new JsonObject
                {
                    ["type"] = "json_schema",
                    ["json_schema"] = new JsonObject
                    {
                        ["name"] = "product_translations_batch",
                        ["strict"] = true,
                        ["schema"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject { ["items"] = new JsonObject { ["type"] = "array", ["items"] = entry } },
                            ["required"] = new JsonArray("items"),
                            ["additionalProperties"] = false
                        }
                    }
                }
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(opts.BaseUrl), "chat/completions"))
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", opts.ApiKey);
            using var response = await http.SendAsync(request, ct);
            var json = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("OpenAI returned {Status} for a product batch", (int)response.StatusCode);
                return output;
            }

            var content = JsonNode.Parse(json)?["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(content)) return output;
            foreach (var item in JsonNode.Parse(content)?["items"]?.AsArray() ?? [])
            {
                var index = item?["index"]?.GetValue<int>() ?? -1;
                if (index < 0 || index >= items.Length) continue;
                var original = items[index];
                var hy = ReadLang(item?["hy"], original);
                var ru = ReadLang(item?["ru"], original);
                if (hy is null || ru is null)
                {
                    logger.LogWarning("Incomplete translation for '{Name}'", original.Name);
                    continue;
                }
                output.Add((original, new ProductTranslations(hy, ru)));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or FormatException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Product batch translation failed");
        }
        return output;
    }

    private const int ProductBatchSize = 10;
    private const string BatchPromptSuffix = """

    BATCH INPUT
    The user message is a JSON array of products, each with an "index", "name", "shortDescription" and "description".
    Return exactly one entry per input product in "items", preserving its "index", with "hy" and "ru" translations.
    Apply all rules above to every product independently. Do not merge, reorder, skip, or add products.
    """;

    private static string Normalize(string name) =>
        string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
}
