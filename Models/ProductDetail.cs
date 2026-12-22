namespace KombologiaCatalog.Models;

public sealed record ProductDetail(string Name, IReadOnlyList<string> Images, string? ShortDescription = null, string? Description = null);
