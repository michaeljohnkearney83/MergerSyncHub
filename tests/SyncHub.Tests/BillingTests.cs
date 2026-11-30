using System.Text;
using System.Text.Json;
using SyncHub.Core.Mapping;
using SyncHub.Core.Sources.Billing;

namespace SyncHub.Tests;

/// <summary>Builds bill export XML for the tests, valid unless a test changes something.</summary>
internal static class Exports
{
    public const string Ns = "urn:synchub:finance:bills:v1";

    public static string Bill(string number = "INV-1", string matter = "101", string fees = "1000.00", string disbursements = "50.00",
        string tax = "210.00", string total = "1260.00", string paid = "0.00", string status = "Issued", string currency = "GBP",
        string modified = "2026-11-30T22:00:00Z") => $"""
        <Bill>
          <BillNumber>{number}</BillNumber><MatterId>{matter}</MatterId><BillDate>2026-11-28</BillDate>
          <Currency>{currency}</Currency><Fees>{fees}</Fees><Disbursements>{disbursements}</Disbursements><Tax>{tax}</Tax>
          <Total>{total}</Total><AmountPaid>{paid}</AmountPaid><Status>{status}</Status><LastModifiedUtc>{modified}</LastModifiedUtc>
        </Bill>
        """;

    public static string File(int count, string total, params string[] bills) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <BillExport xmlns="{Ns}" exportId="FIN-1" generatedAtUtc="2026-11-30T22:00:00Z">
          <ControlTotals billCount="{count}" totalAmount="{total}"/>
          {string.Join("\n", bills)}
        </BillExport>
        """;

    public static BillExportFile Read(string xml) => BillExportReader.Read(new MemoryStream(Encoding.UTF8.GetBytes(xml)));
}

public class BillExportReaderTests
{
    [Fact]
    public void A_valid_export_is_accepted_with_its_header_and_bills()
    {
        var file = Exports.Read(Exports.File(2, "2520.00", Exports.Bill("INV-1"), Exports.Bill("INV-2")));

        Assert.True(file.IsAccepted, file.RejectionReason);
        Assert.Equal("FIN-1", file.Header!.ExportId);
        Assert.Equal(new DateTime(2026, 11, 30, 22, 0, 0, DateTimeKind.Utc), file.Header.GeneratedAtUtc);
        Assert.Equal(["INV-1", "INV-2"], file.Bills.Select(b => b.BillNumber));
        Assert.Equal("1260.00", file.Bills[0].Total);
    }

    [Fact]
    public void A_file_that_is_not_xml_is_rejected()
    {
        var file = Exports.Read("<BillExport><ControlTotals>");
        Assert.False(file.IsAccepted);
        Assert.Contains("not well-formed", file.RejectionReason);
    }

    [Fact]
    public void A_dtd_is_refused_so_external_entities_cannot_be_used_to_read_files()
    {
        // The classic XXE attack: an entity that pulls in a local file
        var xml = $"""
            <?xml version="1.0"?>
            <!DOCTYPE BillExport [ <!ENTITY secret SYSTEM "file:///etc/passwd"> ]>
            <BillExport xmlns="{Exports.Ns}" exportId="&secret;" generatedAtUtc="2026-11-30T22:00:00Z">
              <ControlTotals billCount="0" totalAmount="0"/>
            </BillExport>
            """;

        var file = Exports.Read(xml);

        Assert.False(file.IsAccepted);
        Assert.Contains("not well-formed", file.RejectionReason);   // DTD processing is prohibited outright
    }

    [Theory]
    [InlineData("Draft", "1260.00", "2026-11-30T22:00:00Z")]        // status outside the enumeration
    [InlineData("Issued", "twelve", "2026-11-30T22:00:00Z")]        // not a decimal
    [InlineData("Issued", "1260.00", "2026-11-30T22:00:00")]        // timestamp without Z (not UTC)
    public void A_bill_that_breaks_the_schema_rejects_the_whole_file(string status, string total, string modified)
    {
        var file = Exports.Read(Exports.File(1, "1260.00", Exports.Bill(status: status, total: total, modified: modified)));

        Assert.False(file.IsAccepted);
        Assert.Contains("schema", file.RejectionReason);
    }

    [Fact]
    public void The_same_bill_number_twice_rejects_the_file()
    {
        var file = Exports.Read(Exports.File(2, "2520.00", Exports.Bill("INV-1"), Exports.Bill("INV-1")));
        Assert.False(file.IsAccepted);
        Assert.Contains("schema", file.RejectionReason);
    }

    [Fact]
    public void An_export_in_another_namespace_version_is_rejected()
    {
        var xml = Exports.File(0, "0").Replace(Exports.Ns, "urn:synchub:finance:bills:v2");
        Assert.False(Exports.Read(xml).IsAccepted);
    }

    [Fact]
    public void A_missing_bill_fails_the_control_count()
    {
        // The header promises two bills but only one arrived: a truncated transfer
        var file = Exports.Read(Exports.File(2, "1260.00", Exports.Bill("INV-1")));

        Assert.False(file.IsAccepted);
        Assert.Contains("header says 2 bill(s) but the file contains 1", file.RejectionReason);
    }

    [Fact]
    public void Bills_that_do_not_add_up_to_the_declared_total_fail_the_control_amount()
    {
        var file = Exports.Read(Exports.File(1, "9999.99", Exports.Bill()));
        Assert.False(file.IsAccepted);
        Assert.Contains("Control total mismatch", file.RejectionReason);
    }
}

public class BillMapperTests
{
    private readonly BillMapper _mapper = new("FinanceTest", "MatterTest");

    /// <summary>A bill as the reader produces it, serialised the way the feed stores it as a payload.</summary>
    private static string Payload(Action<BillRecord>? change = null)
    {
        var bill = new BillRecord
        {
            BillNumber = "INV-1", MatterId = "101", BillDate = "2026-11-28", Currency = "GBP",
            Fees = "1000.00", Disbursements = "50.00", Tax = "210.00", Total = "1260.00", AmountPaid = "0.00",
            Status = "Issued", LastModifiedUtc = "2026-11-30T22:00:00Z"
        };
        change?.Invoke(bill);
        return JsonSerializer.Serialize(bill, SyncJson.Options);
    }

    [Fact]
    public void A_valid_bill_is_mapped()
    {
        var result = _mapper.MapBill("INV-1", Payload());

        Assert.True(result.IsSuccess, result.ErrorMessage);
        var bill = result.Value!;
        Assert.Equal(("FinanceTest", "MatterTest", "101"), (bill.Source, bill.MatterSource, bill.SourceMatterKey));
        Assert.Equal(1260.00m, bill.TotalAmount);
        Assert.Equal(new DateTime(2026, 11, 30, 22, 0, 0, DateTimeKind.Utc), bill.SourceModifiedUtc);
        Assert.Equal(DateTimeKind.Utc, bill.SourceModifiedUtc.Kind);
    }

    [Fact]
    public void A_bill_read_from_a_file_maps_without_change()
    {
        // The reader's output and the mapper's input are the same payload shape, so live loads and replays agree
        var file = Exports.Read(Exports.File(1, "1260.00", Exports.Bill()));
        var payload = JsonSerializer.Serialize(file.Bills[0], SyncJson.Options);

        Assert.True(_mapper.MapBill("INV-1", payload).IsSuccess);
    }

    [Theory]
    [InlineData("1260.01", MapErrorTypes.BillTotalMismatch)]   // a penny out is still wrong: it's money
    [InlineData("-1260.00", MapErrorTypes.InvalidAmount)]      // negative
    [InlineData("1260.005", MapErrorTypes.InvalidAmount)]      // more than two decimal places
    [InlineData("1,260.00", MapErrorTypes.InvalidAmount)]      // thousands separators aren't accepted
    public void Totals_must_be_exact_and_well_formed(string total, string expectedError)
    {
        var result = _mapper.MapBill("INV-1", Payload(b => b.Total = total));
        Assert.Equal(expectedError, result.ErrorType);
    }

    [Fact]
    public void Paying_more_than_the_total_is_rejected()
    {
        var result = _mapper.MapBill("INV-1", Payload(b => { b.AmountPaid = "1300.00"; b.Status = "PartPaid"; }));
        Assert.Equal(MapErrorTypes.OverPaid, result.ErrorType);
    }

    [Fact]
    public void A_bill_marked_paid_must_be_paid_in_full()
    {
        var result = _mapper.MapBill("INV-1", Payload(b => { b.AmountPaid = "600.00"; b.Status = "Paid"; }));
        Assert.Equal(MapErrorTypes.PaymentStatusMismatch, result.ErrorType);
    }

    [Theory]
    [InlineData("JPY")]
    [InlineData("")]
    public void Only_supported_currencies_are_accepted(string currency)
    {
        var result = _mapper.MapBill("INV-1", Payload(b => b.Currency = currency));
        Assert.Equal(MapErrorTypes.UnsupportedCurrency, result.ErrorType);
    }

    [Fact]
    public void A_bill_without_a_matter_is_rejected()
    {
        var result = _mapper.MapBill("INV-1", Payload(b => b.MatterId = " "));
        Assert.Equal(MapErrorTypes.MissingMatterReference, result.ErrorType);
    }

    [Fact]
    public void A_bill_without_a_number_is_rejected()
    {
        var result = _mapper.MapBill("file.xml#3", Payload(b => b.BillNumber = null));
        Assert.Equal(MapErrorTypes.MissingBillNumber, result.ErrorType);
    }

    [Fact]
    public void An_edited_payload_that_is_not_json_becomes_a_failure_not_an_exception()
    {
        var result = _mapper.MapBill("INV-1", "{ not json");
        Assert.Equal(MapErrorTypes.MalformedPayload, result.ErrorType);
    }
}
