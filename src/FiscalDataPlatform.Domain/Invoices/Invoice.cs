using System.Globalization;

namespace FiscalDataPlatform.Domain.Invoices;

public sealed record Invoice(string InvoiceId, DateOnly IssuedOn, string CustomerId, string Currency,
    decimal NetAmount, decimal TaxAmount, decimal TotalAmount);

public readonly record struct InvoiceField(string? Text, bool WrongType = false);

public sealed record InvoiceInput(InvoiceField InvoiceId, InvoiceField IssuedOn, InvoiceField CustomerId,
    InvoiceField Currency, InvoiceField NetAmount, InvoiceField TaxAmount, InvoiceField TotalAmount);

public sealed record InvoiceRejection(string Code, string? Field = null);

public static class InvoiceValidation
{
    private const decimal MaximumAmount = 999_999_999.99m;

    public static bool IsNormalized(Invoice invoice) =>
        IsNormalizedIdentifier(invoice.InvoiceId) && IsNormalizedIdentifier(invoice.CustomerId)
        && invoice.Currency is { Length: 3 } currency && currency.All(char.IsAsciiLetterUpper)
        && IsNormalizedAmount(invoice.NetAmount) && IsNormalizedAmount(invoice.TaxAmount)
        && IsNormalizedAmount(invoice.TotalAmount) && invoice.NetAmount + invoice.TaxAmount == invoice.TotalAmount;

    private static bool IsNormalizedIdentifier(string id) =>
        id is { Length: > 0 and <= 128 } && id == id.Trim() && !id.Any(char.IsControl);

    private static bool IsNormalizedAmount(decimal value) =>
        value is >= 0 and <= MaximumAmount && decimal.Round(value, 2) == value;

    public static (Invoice? Invoice, IReadOnlyList<InvoiceRejection> Reasons) Validate(InvoiceInput input)
    {
        var reasons = new List<InvoiceRejection>();
        var invoiceId = ReadIdentifier(input.InvoiceId, "invoiceId", reasons);
        var dateText = ReadRequired(input.IssuedOn, "issuedOn", "invalid_date", reasons);
        var date = default(DateOnly);
        if (dateText is not null && (dateText.Length != 10 || !DateOnly.TryParseExact(dateText, "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out date)))
        {
            reasons.Add(new("invalid_date", "issuedOn"));
        }

        var customerId = ReadIdentifier(input.CustomerId, "customerId", reasons);
        var currency = ReadRequired(input.Currency, "currency", "invalid_currency", reasons)?.Trim();
        if (currency is not null && (currency.Length != 3 || !currency.All(char.IsAsciiLetter)))
        {
            reasons.Add(new("invalid_currency", "currency"));
        }

        var net = ReadAmount(input.NetAmount, "netAmount", reasons);
        var tax = ReadAmount(input.TaxAmount, "taxAmount", reasons);
        var total = ReadAmount(input.TotalAmount, "totalAmount", reasons);
        if (net.HasValue && tax.HasValue && total.HasValue && net.Value + tax.Value != total.Value)
        {
            reasons.Add(new("total_mismatch", "totalAmount"));
        }

        if (reasons.Count != 0)
        {
            return (null, reasons);
        }

        return (new Invoice(invoiceId!, date, customerId!, currency!.ToUpperInvariant(),
            net!.Value, tax!.Value, total!.Value), reasons);
    }

    private static string? ReadIdentifier(InvoiceField field, string name, List<InvoiceRejection> reasons)
    {
        var text = ReadRequired(field, name, "invalid_identifier", reasons);
        var trimmed = text?.Trim();
        if (trimmed is not null && (trimmed.Length > 128 || trimmed.Any(char.IsControl)))
        {
            reasons.Add(new("invalid_identifier", name));
        }

        return trimmed;
    }

    private static decimal? ReadAmount(InvoiceField field, string name, List<InvoiceRejection> reasons)
    {
        var text = ReadRequired(field, name, "invalid_amount", reasons);
        if (text is null)
        {
            return null;
        }

        var point = text.IndexOf('.');
        if (point == 0 || (point >= 0 && text.Length - point - 1 is < 1 or > 2)
            || text.Any(character => !char.IsAsciiDigit(character) && character != '.')
            || !decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            || value > MaximumAmount)
        {
            reasons.Add(new("invalid_amount", name));
            return null;
        }

        return value + 0.00m;
    }

    private static string? ReadRequired(InvoiceField field, string name, string invalidCode, List<InvoiceRejection> reasons)
    {
        if (field.WrongType)
        {
            reasons.Add(new(invalidCode, name));
            return null;
        }

        if (string.IsNullOrWhiteSpace(field.Text))
        {
            reasons.Add(new("required_field", name));
            return null;
        }

        return field.Text;
    }
}
