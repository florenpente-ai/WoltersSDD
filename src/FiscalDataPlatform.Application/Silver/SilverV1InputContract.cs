namespace FiscalDataPlatform.Application.Silver;

public static class SilverV1InputContract
{
    internal static readonly string[] CsvFields =
        ["invoice_id", "issued_on", "customer_id", "currency", "net_amount", "tax_amount", "total_amount"];

    internal const string InvalidEncoding = "invalid_encoding";
    internal const string InvalidCsvHeader = "invalid_csv_header";
    internal const string InvalidCsvSyntax = "invalid_csv_syntax";
    internal const string InvalidJsonRoot = "invalid_json_root";
    internal const string InvalidJsonSyntax = "invalid_json_syntax";

    public static bool IsValidCsvHeader(string[]? header) =>
        header is not null && header.Length == CsvFields.Length && CsvFields.All(header.Contains);

    public static bool IsValidDocumentRejection(string format, string? reason) => format switch
    {
        "csv" => reason is InvalidEncoding or InvalidCsvHeader or InvalidCsvSyntax,
        "json" => reason is InvalidEncoding or InvalidJsonRoot or InvalidJsonSyntax,
        _ => false
    };
}
