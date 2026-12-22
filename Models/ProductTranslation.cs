namespace KombologiaCatalog.Models;

public sealed record TranslatedText(string Name, string? ShortDescription, string? Description);

public sealed record ProductTranslations(TranslatedText Hy, TranslatedText Ru);

public sealed record TermTranslation(string Hy, string Ru);
