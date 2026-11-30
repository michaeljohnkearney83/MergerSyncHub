using System.Globalization;
using SyncHub.Core.Mapping;
using SyncHub.Core.Models;

namespace SyncHub.Core.Sources.Billing;

/// <summary>
/// Turns one bill from the finance export into the hub's shape and applies the business rules. Like the
/// client and matter mappers it never throws for bad data: a bill that breaks a rule becomes a dead letter
/// and the rest of the file loads. The same mapper handles replays, so a corrected bill goes through
/// exactly the same rules.
///
/// Values arrive as text (see <see cref="BillRecord"/>). Live files have already passed the schema, but a
/// replayed payload may have been edited by hand, so every value is parsed and checked again here.
/// </summary>
/// <param name="source">The finance system's source name in the hub.</param>
/// <param name="matterSource">The source whose matters these bills belong to (Firm A's finance bills Firm A's matters).</param>
public sealed class BillMapper(string source = SourceSystems.FirmABilling, string matterSource = SourceSystems.FirmA)
{
    /// <summary>Currencies the combined firm bills in. Anything else needs finance to confirm before it's loaded.</summary>
    public static readonly IReadOnlySet<string> SupportedCurrencies = new HashSet<string>(StringComparer.Ordinal) { "GBP", "USD", "EUR" };

    private static readonly IReadOnlySet<string> Statuses = new HashSet<string>(StringComparer.Ordinal) { "Issued", "PartPaid", "Paid", "WrittenOff" };

    public string Source => source;

    /// <summary>Maps and validates one bill from its JSON payload.</summary>
    /// <param name="sourceKey">The bill's key for dead letters: its bill number, or the file and position if it has none.</param>
    /// <param name="rawJson">The bill as read from the export (a serialised <see cref="BillRecord"/>), or as edited by support.</param>
    /// <returns>The staged bill, or a failure naming the rule it broke.</returns>
    public MapResult<StagedBill> MapBill(string sourceKey, string rawJson)
    {
        if (!SyncJson.TryDeserialize<BillRecord>(rawJson, out var bill, out var error))
            return Fail(sourceKey, MapErrorTypes.MalformedPayload, error);

        var billNumber = Text.Clean(bill.BillNumber, 30);
        if (billNumber is null)
            return Fail(sourceKey, MapErrorTypes.MissingBillNumber, "The bill has no bill number.");

        var matterKey = Text.Clean(bill.MatterId, 50);
        if (matterKey is null)
            return Fail(sourceKey, MapErrorTypes.MissingMatterReference, $"Bill {billNumber} has no matter id.");

        if (!Text.TryParseIsoDate(bill.BillDate, out var billDate) || billDate is null)
            return Fail(sourceKey, MapErrorTypes.InvalidDate, $"Bill {billNumber} has a missing or invalid bill date '{bill.BillDate}' (expected yyyy-MM-dd).");

        if (!DateTime.TryParse(bill.LastModifiedUtc, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var modifiedUtc))
            return Fail(sourceKey, MapErrorTypes.InvalidDate, $"Bill {billNumber} has a missing or invalid LastModifiedUtc '{bill.LastModifiedUtc}'.");

        var currency = bill.Currency?.Trim().ToUpperInvariant();
        if (currency is null || !SupportedCurrencies.Contains(currency))
            return Fail(sourceKey, MapErrorTypes.UnsupportedCurrency,
                $"Bill {billNumber} is in '{bill.Currency}'; the hub accepts {string.Join(", ", SupportedCurrencies)}.");

        var status = bill.Status?.Trim();
        if (status is null || !Statuses.Contains(status))
            return Fail(sourceKey, MapErrorTypes.InvalidStatus,
                $"Bill {billNumber} has status '{bill.Status}'; expected one of {string.Join(", ", Statuses)}.");

        if (!TryMoney(bill.Fees, out var fees) || !TryMoney(bill.Disbursements, out var disbursements) ||
            !TryMoney(bill.Tax, out var tax) || !TryMoney(bill.Total, out var total) || !TryMoney(bill.AmountPaid, out var paid))
            return Fail(sourceKey, MapErrorTypes.InvalidAmount,
                $"Bill {billNumber} has a missing, negative or non-numeric amount (fees, disbursements, tax, total and amount paid must all be 0 or more).");

        // The total must be exactly the sum of its parts: decimal arithmetic, no tolerance, because it's money.
        if (fees + disbursements + tax != total)
            return Fail(sourceKey, MapErrorTypes.BillTotalMismatch,
                $"Bill {billNumber}: fees {fees:0.00} + disbursements {disbursements:0.00} + tax {tax:0.00} = {fees + disbursements + tax:0.00}, but the total is {total:0.00}.");

        if (paid > total)
            return Fail(sourceKey, MapErrorTypes.OverPaid, $"Bill {billNumber} shows {paid:0.00} paid against a total of {total:0.00}.");

        if (status == "Paid" && paid != total)
            return Fail(sourceKey, MapErrorTypes.PaymentStatusMismatch,
                $"Bill {billNumber} is marked Paid but only {paid:0.00} of {total:0.00} has been paid.");

        return MapResult<StagedBill>.Success(new StagedBill(
            Source: source,
            SourceBillKey: billNumber,
            MatterSource: matterSource,
            SourceMatterKey: matterKey,
            BillNumber: billNumber,
            BillDate: billDate.Value,
            Currency: currency,
            FeesAmount: fees,
            DisbursementsAmount: disbursements,
            TaxAmount: tax,
            TotalAmount: total,
            AmountPaid: paid,
            Status: status,
            SourceModifiedUtc: modifiedUtc,
            SourceFile: null,
            RawPayload: rawJson), sourceKey);
    }

    /// <summary>Parses an amount: invariant culture (a dot for decimals), two decimal places at most, never negative.</summary>
    private static bool TryMoney(string? value, out decimal amount) =>
        decimal.TryParse(value, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite,
            CultureInfo.InvariantCulture, out amount)
        && amount == decimal.Round(amount, 2);

    private static MapResult<StagedBill> Fail(string sourceKey, string errorType, string message) =>
        MapResult<StagedBill>.Failure(sourceKey, errorType, message);
}
