using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Backend.Services;

// Reads a supplier CSV and checks every row. The raw values are kept exactly as they arrived.
public static class StockCsv
{
    public record StagedRow(int LineNo, string RawSku, string RawName, string RawPrice, string RawStock, bool IsValid, string Reason);

    public static List<StagedRow> Check(string text)
    {
        var rows = ParseCsv(text);
        if (rows.Count == 0) throw new FormatException("The file is empty.");

        var header = rows[0].Select(h => h.Trim().ToLowerInvariant()).ToList();
        var skuCol = header.IndexOf("sku");
        var nameCol = header.IndexOf("name");
        var priceCol = header.IndexOf("price");
        var stockCol = header.IndexOf("stock");
        if (skuCol < 0 || nameCol < 0 || priceCol < 0 || stockCol < 0)
            throw new FormatException("The file needs the columns sku, name, price and stock.");

        var result = new List<StagedRow>();
        for (var i = 1; i < rows.Count; i++)
        {
            var fields = rows[i];
            string Field(int col) => col < fields.Length ? fields[col] : "";

            var sku = Field(skuCol);
            var name = Field(nameCol);
            var price = Field(priceCol);
            var stock = Field(stockCol);

            var reasons = new List<string?>
            {
                string.IsNullOrWhiteSpace(sku) ? "sku is empty" : null,
                string.IsNullOrWhiteSpace(name) ? "name is empty" : null,
                CheckPrice(price),
                CheckStock(stock),
            }.Where(r => r != null).ToList();

            result.Add(new StagedRow(i, sku, name, price, stock, reasons.Count == 0, string.Join("; ", reasons)));
        }
        return result;
    }

    private static string? CheckPrice(string raw)
    {
        var value = raw.Trim();
        if (value == "") return "price is empty";
        if (!Regex.IsMatch(value, "^[0-9]+(\\.[0-9]+)?$")) return "price must be a number with a dot, like 6.50";
        return decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) && amount > 0
            ? null
            : "price must be above zero";
    }

    private static string? CheckStock(string raw)
    {
        var value = raw.Trim();
        if (value == "") return "stock is empty";
        if (Regex.IsMatch(value, "^-[0-9]+$")) return "stock cannot be negative";
        if (!Regex.IsMatch(value, "^[0-9]+$")) return "stock must be a whole number";
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _) ? null : "stock is too big";
    }

    // Splits CSV text into rows of fields. Handles quoted fields ("12,90") and blank lines.
    private static List<string[]> ParseCsv(string text)
    {
        var rows = new List<string[]>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') inQuotes = false;
                else field.Append(c);
            }
            else if (c == '"') inQuotes = true;
            else if (c == ',') { fields.Add(field.ToString()); field.Clear(); }
            else if (c == '\n' || c == '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                fields.Add(field.ToString());
                field.Clear();
                AddIfNotBlank(rows, fields);
                fields.Clear();
            }
            else field.Append(c);
        }

        fields.Add(field.ToString());
        AddIfNotBlank(rows, fields);
        return rows;
    }

    private static void AddIfNotBlank(List<string[]> rows, List<string> fields)
    {
        if (fields.Any(f => f.Trim() != "")) rows.Add(fields.ToArray());
    }
}
