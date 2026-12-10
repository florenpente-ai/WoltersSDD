using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FiscalDataPlatform.Application.Bronze;
using FiscalDataPlatform.Application.Silver;
using Xunit;

namespace FiscalDataPlatform.UnitTests;

public sealed class SilverProcessorTests
{
    private const string Header = "invoice_id,issued_on,customer_id,currency,net_amount,tax_amount,total_amount";
    private const string Valid = "A,2024-02-29,C,eur,0.10,0.20,0.30";
    private static readonly string Id = new('a', 64);
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Verifies_nonseekable_source_with_bom_before_reading_result_store()
    {
        var source = new TestBronze("csv", "\uFEFF" + Header + "\r\n" + Valid);
        var store = new TestResults();
        using var processor = Create(source, store);
        var first = await processor.ProcessAsync(Id, TestToken);
        Assert.Equal(SilverOutcome.Published, first.Outcome);
        Assert.Equal(source.Metadata.Sha256, first.Result!.SourceSha256);
        Assert.Single(first.Result.Accepted!);
        Assert.Equal(SilverOutcome.Replayed, (await processor.ProcessAsync(Id, TestToken)).Outcome);
        var reads = store.Reads;

        source.Bytes[^1] = (byte)'1';

        Assert.Equal(SilverOutcome.IntegrityMismatch, (await processor.ProcessAsync(Id, TestToken)).Outcome);
        Assert.Equal(reads, store.Reads);
        Assert.Same(first.Result, await processor.ReadAsync(Id, TestToken));
        var emptyStore = new TestResults();
        using var second = Create(source, emptyStore);
        Assert.Equal(SilverOutcome.IntegrityMismatch, (await second.ProcessAsync(Id, TestToken)).Outcome);
        Assert.Equal(0, emptyStore.Reads);
    }

    [Fact]
    public async Task Missing_unreadable_and_understated_Bronze_inputs_do_not_publish()
    {
        var source = new TestBronze("json", "[]") { Missing = true };
        var store = new TestResults();
        using var processor = Create(source, store, maxBytes: 2);
        Assert.Equal(SilverOutcome.SourceNotFound, (await processor.ProcessAsync(Id, TestToken)).Outcome);
        source.Missing = false;
        source.OpenStream = () => throw new IOException("Synthetic read failure.");
        await Assert.ThrowsAsync<IOException>(() => processor.ProcessAsync(Id, TestToken));
        source.OpenStream = null;
        source.Bytes = "[] "u8.ToArray();
        Assert.Equal(SilverOutcome.TooLarge, (await processor.ProcessAsync(Id, TestToken)).Outcome);
        Assert.Equal(0, store.Reads);
        Assert.Null(store.Result);
    }

    [Fact]
    public async Task Read_and_publication_cancellations_leave_no_result_and_allow_retry()
    {
        var source = new TestBronze("json", "[]");
        var store = new TestResults();
        using var read = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        using var publish = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        using var processor = Create(source, store);
        source.OpenStream = () => new CancelingStream(read);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.ProcessAsync(Id, read.Token));
        Assert.Equal(0, store.Reads);
        source.OpenStream = null;
        store.BeforePublish = publish.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.ProcessAsync(Id, publish.Token));
        Assert.Null(store.Result);
        store.BeforePublish = null;

        Assert.Equal(SilverOutcome.Published, (await processor.ProcessAsync(Id, TestToken)).Outcome);
    }

    [Theory]
    [InlineData("csv", "missing", "invalid_csv_header")]
    [InlineData("csv", "invoice_id,invoice_id,customer_id,currency,net_amount,tax_amount,total_amount", "invalid_csv_header")]
    [InlineData("csv", Header + "\n" + Valid + "\n\"unclosed\nlast", "invalid_csv_syntax")]
    [InlineData("json", "[{},", "invalid_json_syntax")]
    [InlineData("json", "{}", "invalid_json_root")]
    [InlineData("json", "", "invalid_json_syntax")]
    public async Task Unrecoverable_documents_publish_only_a_stable_reason(string format, string text, string reason)
    {
        var source = new TestBronze(format, text);
        var store = new TestResults();
        using var processor = Create(source, store);
        var result = (await processor.ProcessAsync(Id, TestToken)).Result!;
        Assert.Equal(SilverResult.DocumentRejected, result.Status);
        Assert.Equal(reason, result.DocumentReason);
        Assert.Null(result.Counts);
        Assert.Null(result.Accepted);
        Assert.Null(result.Rejected);
        Assert.Null(result.Duplicates);
        Assert.Same(result, (await processor.ProcessAsync(Id, TestToken)).Result);
    }

    [Fact]
    public async Task Strict_encoding_and_JSON_depth_are_document_boundaries()
    {
        var encoding = new TestBronze("json", [0xff, 0x5b, 0x5d]);
        var nested = new TestBronze("json", new string('[', 65) + new string(']', 65));
        using var first = Create(encoding, new TestResults());
        using var second = Create(nested, new TestResults());
        Assert.Equal("invalid_encoding", (await first.ProcessAsync(Id, TestToken)).Result!.DocumentReason);
        Assert.Equal("invalid_json_syntax", (await second.ProcessAsync(Id, TestToken)).Result!.DocumentReason);
    }

    [Theory]
    [InlineData("csv", Header)]
    [InlineData("json", "[]")]
    public async Task Valid_empty_documents_have_zero_counts(string format, string text)
    {
        using var processor = Create(new TestBronze(format, text), new TestResults());
        var result = (await processor.ProcessAsync(Id, TestToken)).Result!;

        Assert.Equal(SilverResult.Completed, result.Status);
        Assert.Equal(new SilverCounts(0, 0, 0, 0), result.Counts);
    }

    [Fact]
    public async Task Csv_recovers_from_short_row_and_retains_logical_ordinal_and_header_order()
    {
        const string reordered = "customer_id,issued_on,invoice_id,currency,net_amount,tax_amount,total_amount";
        const string text = reordered + "\r\nC,2024-02-29,\"broken\nidentifier\",EUR,1,2,3\r\n\r\nshort,row\r\nC,2024-02-29,A,eur,0.10,0.20,0.30";
        using var processor = Create(new TestBronze("csv", text), new TestResults());
        var result = (await processor.ProcessAsync(Id, TestToken)).Result!;

        Assert.Equal(new SilverCounts(3, 1, 0, 2), result.Counts);
        Assert.Equal(reordered.Split(','), result.CsvHeader);
        Assert.Equal(3, Assert.Single(result.Accepted!).SourceOrdinal);
        Assert.Equal("broken\nidentifier", result.Rejected![0].Evidence.CsvFields![2].Replace("\r\n", "\n"));
        Assert.Equal("invalid_identifier", Assert.Single(result.Rejected[0].Reasons).Code);
        Assert.Equal(new[] { "short", "row" }, result.Rejected[1].Evidence.CsvFields);
        Assert.Equal("invalid_record_shape", Assert.Single(result.Rejected[1].Reasons).Code);
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    [InlineData("\r")]
    public async Task Csv_rejection_evidence_preserves_empty_lines_and_escaped_quotes(string newline)
    {
        var quoted = "\"line 1" + newline + newline + "line \"\"2\"\"\"";
        var row = quoted + ",2024-02-29,C,EUR,0.10,0.20,0.30";
        var text = string.Join(newline, Header, row, "", Valid);
        using var processor = Create(new TestBronze("csv", text), new TestResults());
        var result = (await processor.ProcessAsync(Id, TestToken)).Result!;

        Assert.Equal(new SilverCounts(2, 1, 0, 1), result.Counts);
        var rejected = Assert.Single(result.Rejected!);
        Assert.Equal(1, rejected.SourceOrdinal);
        Assert.Equal("line 1" + newline + newline + "line \"2\"", rejected.Evidence.CsvFields![0]);
        Assert.Equal(2, Assert.Single(result.Accepted!).SourceOrdinal);
    }

    [Fact]
    public async Task Json_shape_errors_keep_element_text_and_do_not_hide_later_records()
    {
        const string nested = "[{\"evidence\":true}]";
        var text = "[" + nested + ",{\"invoiceId\":\"A\",\"invoiceId\":\"A\"},"
            + "{\"unknown\":1}," + JsonInvoice("0.30") + "]";
        using var processor = Create(new TestBronze("json", text), new TestResults());
        var result = (await processor.ProcessAsync(Id, TestToken)).Result!;

        Assert.Equal(new SilverCounts(4, 1, 0, 3), result.Counts);
        Assert.Equal(4, Assert.Single(result.Accepted!).SourceOrdinal);
        Assert.Equal(nested, result.Rejected![0].Evidence.JsonElement);
        Assert.All(result.Rejected, item => Assert.Equal("invalid_record_shape", Assert.Single(item.Reasons).Code));
    }

    [Theory]
    [InlineData("""{"invoiceId":"\uD800"}""")]
    [InlineData("""{"\uD800":"A"}""")]
    public async Task Undecodable_escaped_JSON_text_rejects_only_its_record(string invalidElement)
    {
        using var processor = Create(new TestBronze("json", "[" + invalidElement + "," + JsonInvoice("0.30") + "]"),
            new TestResults());
        var result = (await processor.ProcessAsync(Id, TestToken)).Result!;

        Assert.Equal(2, Assert.Single(result.Accepted!).SourceOrdinal);
        var rejected = Assert.Single(result.Rejected!);
        Assert.Equal(1, rejected.SourceOrdinal);
        Assert.Equal(invalidElement, rejected.Evidence.JsonElement);
        Assert.Equal("invalid_record_shape", Assert.Single(rejected.Reasons).Code);
    }

    [Fact]
    public async Task Csv_and_Json_share_decimal_rules_and_canonical_invoice_fields()
    {
        using var csv = Create(new TestBronze("csv", Header + "\n" + Valid), new TestResults());
        using var json = Create(new TestBronze("json", "[" + JsonInvoice("0.30") + "]"), new TestResults());
        var first = Assert.Single((await csv.ProcessAsync(Id, TestToken)).Result!.Accepted!).Invoice;
        var second = Assert.Single((await json.ProcessAsync(Id, TestToken)).Result!.Accepted!).Invoice;

        Assert.Equal(first, second);
        Assert.Equal("A", second.InvoiceId);
        Assert.Equal("EUR", second.Currency);
        Assert.Equal(new DateOnly(2024, 2, 29), second.IssuedOn);
        Assert.Equal(0.30m, second.TotalAmount);
        Assert.Equal("0.30", JsonSerializer.Serialize(second.TotalAmount));
    }

    [Theory]
    [InlineData("0.301", "invalid_amount")]
    [InlineData("0.31", "total_mismatch")]
    [InlineData("3e-1", "invalid_amount")]
    [InlineData("-0.30", "invalid_amount")]
    [InlineData("1000000000.00", "invalid_amount")]
    [InlineData("\"0.30\"", "invalid_amount")]
    [InlineData("null", "required_field")]
    public async Task Json_numeric_rejections_are_explicit(string total, string reason)
    {
        using var processor = Create(new TestBronze("json", "[" + JsonInvoice(total) + "]"), new TestResults());
        var rejection = Assert.Single((await processor.ProcessAsync(Id, TestToken)).Result!.Rejected!);
        Assert.Equal(reason, Assert.Single(rejection.Reasons).Code);
        Assert.Equal("totalAmount", rejection.Reasons[0].Field);
    }

    [Fact]
    public async Task Field_failures_are_reported_in_canonical_order()
    {
        var text = Header + "\n,2023-02-29,C,EUR1,\"1,00\",+0,0";
        using var processor = Create(new TestBronze("csv", text), new TestResults());
        var reasons = Assert.Single((await processor.ProcessAsync(Id, TestToken)).Result!.Rejected!).Reasons;
        Assert.Equal(["required_field", "invalid_date", "invalid_currency", "invalid_amount", "invalid_amount"],
            reasons.Select(reason => reason.Code));
        Assert.Equal(["invoiceId", "issuedOn", "currency", "netAmount", "taxAmount"], reasons.Select(reason => reason.Field));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejects_all_conflicting_variants_and_validates_before_grouping(bool reverse)
    {
        string[] variants = [Valid, Valid, "A,2024-02-28,C,EUR,0.10,0.20,0.30"];
        var rows = reverse ? variants.Reverse() : variants;
        var text = Header + "\n" + string.Join('\n', rows)
            + "\nA,invalid,C,EUR,0.10,0.20,0.30\na,2024-02-29,C,EUR,0.10,0.20,0.30";
        using var processor = Create(new TestBronze("csv", text), new TestResults());
        var result = (await processor.ProcessAsync(Id, TestToken)).Result!;
        Assert.Equal(new SilverCounts(5, 1, 0, 4), result.Counts);
        Assert.Equal(5, Assert.Single(result.Accepted!).SourceOrdinal);
        Assert.Equal([1, 2, 3, 4], result.Rejected!.Select(item => item.SourceOrdinal));
        Assert.All(result.Rejected!.Take(3), item => Assert.Equal("invoice_identity_conflict", Assert.Single(item.Reasons).Code));
        Assert.Equal("invalid_date", Assert.Single(result.Rejected![3].Reasons).Code);
    }

    [Theory]
    [InlineData("csv", Header + "\n" + Valid + "\n" + Valid)]
    [InlineData("json", "[{},{}]")]
    public async Task Record_bound_applies_to_parsing_and_a_cached_result(string format, string text)
    {
        var source = new TestBronze(format, text);
        var store = new TestResults();
        using var limited = Create(source, store, maxRecords: 1);
        Assert.Equal(SilverOutcome.TooLarge, (await limited.ProcessAsync(Id, TestToken)).Outcome);
        Assert.Null(store.Result);
        using var full = Create(source, store);
        Assert.Equal(SilverOutcome.Published, (await full.ProcessAsync(Id, TestToken)).Outcome);
        Assert.Equal(SilverOutcome.TooLarge, (await limited.ProcessAsync(Id, TestToken)).Outcome);
    }

    [Fact]
    public async Task Exact_duplicates_point_to_the_earliest_normalized_record()
    {
        var text = Header + "\n" + Valid + "\n A ,2024-02-29,C,EUR,0.1,0.2,0.3";
        using var processor = Create(new TestBronze("csv", text), new TestResults());
        var result = (await processor.ProcessAsync(Id, TestToken)).Result!;
        Assert.Equal(new SilverCounts(2, 1, 1, 0), result.Counts);
        Assert.Equal(1, Assert.Single(result.Accepted!).SourceOrdinal);
        Assert.Equal(new SilverDuplicate(2, 1), Assert.Single(result.Duplicates!));
    }

    private static string JsonInvoice(string total) =>
        $$"""{"invoiceId":" A ","issuedOn":"2024-02-29","customerId":" C ","currency":" eur ","netAmount":0.1,"taxAmount":0.2,"totalAmount":{{total}}}""";

    private static SilverProcessor Create(TestBronze source, TestResults results,
        int maxBytes = SilverProcessor.DefaultMaxInputBytes, int maxRecords = SilverProcessor.DefaultMaxRecords) =>
        new(new BronzeIngestion(source, TimeProvider.System, 1024), results, maxBytes, maxRecords);

    private sealed class TestBronze(string format, byte[] bytes) : IBronzeStore
    {
        internal TestBronze(string format, string text) : this(format, Encoding.UTF8.GetBytes(text)) { }
        internal byte[] Bytes { get; set; } = bytes;
        internal BronzeMetadata Metadata { get; } = new(Id, "sample." + format, DateTimeOffset.UtcNow, format,
            bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        internal bool Missing { get; set; }
        internal Func<Stream>? OpenStream { get; set; }

        public Task<BronzeContent?> OpenContentAsync(string ingestionId, CancellationToken cancellationToken) =>
            Task.FromResult(Missing ? null : new BronzeContent(Metadata, OpenStream?.Invoke() ?? new UnseekableStream(Bytes)));

        public Task<BronzeMetadata?> ReadMetadataAsync(string ingestionId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<BronzePublication> PublishAsync(string ingestionId,
            Func<Stream, CancellationToken, Task<BronzeEntry>> write, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class UnseekableStream(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    }

    private sealed class CancelingStream(CancellationTokenSource source) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            source.Cancel();
            return ValueTask.FromCanceled<int>(cancellationToken);
        }
    }

    private sealed class TestResults : ISilverResultStore
    {
        internal SilverResult? Result { get; private set; }
        internal int Reads { get; private set; }
        internal Action? BeforePublish { get; set; }

        public Task<SilverResult?> ReadAsync(string ingestionId, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult(Result);
        }

        public Task<SilverPublication> PublishAsync(SilverResult result, CancellationToken cancellationToken)
        {
            BeforePublish?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (Result is not null)
            {
                return Task.FromResult(new SilverPublication(Result, false));
            }

            Result = result;
            return Task.FromResult(new SilverPublication(result, true));
        }
    }
}
