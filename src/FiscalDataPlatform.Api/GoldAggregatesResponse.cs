using System.Globalization;
using FiscalDataPlatform.Application.Gold;

namespace FiscalDataPlatform.Api;

internal sealed record GoldAggregatesResponse(
    string SnapshotId, GoldAggregatesResponse.CurrencyAggregate[] TotalsByCurrency,
    GoldAggregatesResponse.CustomerAggregate[] ByCustomer, GoldAggregatesResponse.MonthAggregate[] ByMonth,
    GoldAggregatesResponse.RateAggregate[] ByVatRate, GoldAggregatesResponse.CombinedAggregate[] ByCustomerMonthVatRate)
{
    internal static GoldAggregatesResponse From(GoldSnapshot snapshot)
    {
        var views = snapshot.Aggregates;
        return new(snapshot.Summary.SnapshotId,
            views.TotalsByCurrency.Select(row => new CurrencyAggregate(row)).ToArray(),
            views.ByCustomer.Select(row => new CustomerAggregate(row.CustomerId!, row)).ToArray(),
            views.ByMonth.Select(row => new MonthAggregate(row.Month!, row)).ToArray(),
            views.ByVatRate.Select(row => new RateAggregate(FormatRate(row.VatRate), row)).ToArray(),
            views.ByCustomerMonthVatRate.Select(row => new CombinedAggregate(row.CustomerId!, row.Month!, FormatRate(row.VatRate), row)).ToArray());
    }

    private static string Format(decimal amount) => amount.ToString("F2", CultureInfo.InvariantCulture);

    private static string? FormatRate(decimal? rate) => rate is { } value ? Format(value) : null;

    internal class CurrencyAggregate(GoldAggregate row)
    {
        public string Currency { get; } = row.Currency;
        public int InvoiceCount { get; } = row.Amounts.InvoiceCount;
        public string NetAmount { get; } = Format(row.Amounts.NetAmount);
        public string VatAmount { get; } = Format(row.Amounts.VatAmount);
        public string GrossAmount { get; } = Format(row.Amounts.GrossAmount);
    }

    internal sealed class CustomerAggregate(string customerId, GoldAggregate row) : CurrencyAggregate(row)
    {
        public string CustomerId { get; } = customerId;
    }

    internal sealed class MonthAggregate(string month, GoldAggregate row) : CurrencyAggregate(row)
    {
        public string Month { get; } = month;
    }

    internal sealed class RateAggregate(string? vatRate, GoldAggregate row) : CurrencyAggregate(row)
    {
        public string? VatRate { get; } = vatRate;
    }

    internal sealed class CombinedAggregate(string customerId, string month, string? vatRate, GoldAggregate row) : CurrencyAggregate(row)
    {
        public string CustomerId { get; } = customerId;
        public string Month { get; } = month;
        public string? VatRate { get; } = vatRate;
    }
}
