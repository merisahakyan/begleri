namespace KombologiaCatalog.Services;

public sealed class OpenAiOptions
{
    public string? ApiKey { get; set; }
    public string Model { get; set; } = "gpt-5-mini";
    public string BaseUrl { get; set; } = "https://api.openai.com/v1/";
}
