namespace KombologiaCatalog.Services;

public static class PriceFilter
{
    public const decimal MaxPriceEuro = 60m;

    public static decimal? ParsePrice(string? text)
    {
        var match = System.Text.RegularExpressions.Regex.Match(text ?? "", @"\d[\d.,]*");
        if (!match.Success) return null;
        var number = match.Value.TrimEnd('.', ',');
        if (number.Contains(','))
            number = number.Replace(".", "").Replace(',', '.');
        else if (System.Text.RegularExpressions.Regex.IsMatch(number, @"^\d{1,3}(\.\d{3})+$"))
            number = number.Replace(".", "");
        return decimal.TryParse(number, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    public static bool IsShown(string? price) => ParsePrice(price) is { } p && p <= MaxPriceEuro;
}
