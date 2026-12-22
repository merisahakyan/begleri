namespace KombologiaCatalog.Services;

public sealed class LanguageState
{
    public static readonly string[] Supported = ["hy", "en", "ru"];

    public string Current { get; private set; } = "en";

    public event Action? Changed;

    public void SetLanguage(string language)
    {
        language = language?.ToLowerInvariant() ?? "en";
        if (!Supported.Contains(language) || language == Current) return;
        Current = language;
        Changed?.Invoke();
    }
}
