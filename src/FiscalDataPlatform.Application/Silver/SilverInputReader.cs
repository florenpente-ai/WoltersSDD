using System.Text;
using System.Text.Json;
using FiscalDataPlatform.Domain.Invoices;
using static FiscalDataPlatform.Application.Silver.SilverV1InputContract;

namespace FiscalDataPlatform.Application.Silver;

internal sealed record SourceRecord(int Ordinal, SilverEvidence Evidence, InvoiceInput? Input);
internal sealed record SilverDocument(IReadOnlyList<SourceRecord> Records, string[]? CsvHeader = null, string? Reason = null);

internal static class SilverInputReader
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly string[] JsonFields =
        ["invoiceId", "issuedOn", "customerId", "currency", "netAmount", "taxAmount", "totalAmount"];

    internal static SilverDocument Read(ReadOnlySpan<byte> bytes, string format, int maxRecords, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string text;
        try
        {
            if (bytes.StartsWith([(byte)0xef, (byte)0xbb, (byte)0xbf]))
            {
                bytes = bytes[3..];
            }

            text = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return new([], Reason: InvalidEncoding);
        }

        return format switch
        {
            "csv" => ReadCsv(text, maxRecords, token),
            "json" => ReadJson(text, maxRecords, token),
            _ => throw new IOException("Unexpected Bronze format.")
        };
    }

    private static SilverDocument ReadCsv(string text, int maxRecords, CancellationToken token)
    {
        try
        {
            using var rows = SilverCsvReader.ReadRecords(text, token).GetEnumerator();
            if (!rows.MoveNext())
            {
                return new([], Reason: InvalidCsvHeader);
            }

            var header = rows.Current;
            if (!IsValidCsvHeader(header))
            {
                return new([], Reason: InvalidCsvHeader);
            }

            var positions = CsvFields.Select(field => Array.IndexOf(header, field)).ToArray();
            var records = new List<SourceRecord>();
            while (rows.MoveNext())
            {
                token.ThrowIfCancellationRequested();
                CheckRecordLimit(records.Count, maxRecords);
                var fields = rows.Current;
                var input = fields.Length == header.Length
                    ? CreateInput(positions.Select(position => new InvoiceField(fields[position])).ToArray())
                    : null;
                records.Add(new(records.Count + 1, new(CsvFields: fields), input));
            }

            return new(records, header);
        }
        catch (FormatException)
        {
            return new([], Reason: InvalidCsvSyntax);
        }
    }

    private static SilverDocument ReadJson(string text, int maxRecords, CancellationToken token)
    {
        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 64 });
            token.ThrowIfCancellationRequested();
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return new([], Reason: InvalidJsonRoot);
            }

            CheckRecordLimit(document.RootElement.GetArrayLength() - 1, maxRecords);
            var records = new List<SourceRecord>();
            foreach (var element in document.RootElement.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                records.Add(new(records.Count + 1, new(JsonElement: element.GetRawText()), ReadJsonRecord(element)));
            }

            return new(records);
        }
        catch (JsonException)
        {
            return new([], Reason: InvalidJsonSyntax);
        }
    }

    private static InvoiceInput? ReadJsonRecord(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var fields = new InvoiceField[JsonFields.Length];
        var seen = new bool[JsonFields.Length];
        try
        {
            foreach (var property in element.EnumerateObject())
            {
                var position = Array.IndexOf(JsonFields, property.Name);
                if (position < 0 || seen[position])
                {
                    return null;
                }

                seen[position] = true;
                var kind = property.Value.ValueKind;
                fields[position] = kind switch
                {
                    JsonValueKind.Null => default,
                    JsonValueKind.String when position < 4 => new(property.Value.GetString()),
                    JsonValueKind.Number when position >= 4 => new(property.Value.GetRawText()),
                    _ => new(null, WrongType: true)
                };
            }
        }
        catch (InvalidOperationException)
        {
            // A parsed JSON element can contain an escaped Unicode surrogate that cannot be decoded.
            return null;
        }

        return CreateInput(fields);
    }

    private static InvoiceInput CreateInput(InvoiceField[] fields) =>
        new(fields[0], fields[1], fields[2], fields[3], fields[4], fields[5], fields[6]);

    private static void CheckRecordLimit(int recordsAlreadyRead, int maxRecords)
    {
        if (recordsAlreadyRead >= maxRecords)
        {
            throw new SilverLimitExceededException();
        }
    }
}

internal sealed class SilverLimitExceededException : Exception;
