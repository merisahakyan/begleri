namespace KombologiaCatalog.Models;

public sealed record ProductModel(
    string Name,
    string ImageUrl,
    string ProductUrl,
    string Category,
    string? Price = null)
{
    public string Slug => Uri.TryCreate(ProductUrl, UriKind.Absolute, out var uri)
        ? uri.Segments.Last().Trim('/')
        : ProductUrl.Trim('/');
}
