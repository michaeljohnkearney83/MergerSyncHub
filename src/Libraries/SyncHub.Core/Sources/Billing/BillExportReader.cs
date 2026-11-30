using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;

namespace SyncHub.Core.Sources.Billing;

/// <summary>The export's header: who produced it, when, and the control totals it claims.</summary>
public sealed record BillExportHeader(string ExportId, DateTime GeneratedAtUtc, int DeclaredBillCount, decimal DeclaredTotalAmount);

/// <summary>
/// One bill exactly as it appeared in the export, every value still text. It is stored as the dead-letter
/// payload (JSON), so support can correct a field and replay it through <see cref="BillMapper"/>.
/// </summary>
public sealed class BillRecord
{
    public string? BillNumber { get; set; }
    public string? MatterId { get; set; }
    public string? BillDate { get; set; }
    public string? Currency { get; set; }
    public string? Fees { get; set; }
    public string? Disbursements { get; set; }
    public string? Tax { get; set; }
    public string? Total { get; set; }
    public string? AmountPaid { get; set; }
    public string? Status { get; set; }
    public string? LastModifiedUtc { get; set; }
}

/// <summary>A read export: accepted with its header and bills, or rejected whole with the reason.</summary>
public sealed record BillExportFile(BillExportHeader? Header, IReadOnlyList<BillRecord> Bills, string? RejectionReason)
{
    public bool IsAccepted => RejectionReason is null;

    /// <summary>A file that can't be loaded at all; none of its bills are used.</summary>
    public static BillExportFile Rejected(string reason, BillExportHeader? header = null) => new(header, [], reason);
}

/// <summary>
/// Reads Firm A finance's XML bill export. File-level checks happen here and reject the whole file:
///   1. well-formed XML, with DTDs and external entities refused (XXE: a file must not be able to make
///      the reader fetch URLs or read local files);
///   2. valid against BillExport.xsd (shape, types, UTC timestamps, no duplicate bill numbers);
///   3. control totals: the bill count and amount in the header match the bills that actually arrived,
///      which catches a truncated transfer or a file read while finance was still writing it.
/// Per-bill business rules are left to <see cref="BillMapper"/>, so one bad bill doesn't stop the rest.
/// Pure: it reads a stream and never touches the network or the disk.
/// </summary>
public static class BillExportReader
{
    public const string Namespace = "urn:synchub:finance:bills:v1";
    private const int MaxErrorsReported = 5;

    private static readonly XNamespace Ns = Namespace;
    private static readonly XmlSchemaSet Schema = LoadSchema();

    /// <summary>Reads and checks one export file.</summary>
    /// <param name="xml">The file's content. Not closed by this method.</param>
    /// <returns>The header and bills, or a rejection explaining what's wrong with the file (never throws for bad content).</returns>
    public static BillExportFile Read(Stream xml)
    {
        var errors = new List<string>();
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,   // no DTDs at all: closes off XXE and "billion laughs"
            XmlResolver = null,                       // never resolve external resources
            ValidationType = ValidationType.Schema,
            Schemas = Schema,
            CloseInput = false
        };
        settings.ValidationFlags |= XmlSchemaValidationFlags.ReportValidationWarnings;
        settings.ValidationEventHandler += (_, e) =>
        {
            if (errors.Count < MaxErrorsReported)
                errors.Add($"line {e.Exception.LineNumber}, position {e.Exception.LinePosition}: {e.Message}");
        };

        XDocument document;
        try
        {
            using var reader = XmlReader.Create(xml, settings);
            document = XDocument.Load(reader, LoadOptions.SetLineInfo);
        }
        catch (XmlException ex)
        {
            return BillExportFile.Rejected($"The file is not well-formed XML: {ex.Message}");
        }

        if (errors.Count > 0)
            return BillExportFile.Rejected("The file does not match the bill export schema (v1): " + string.Join("; ", errors));

        var root = document.Root!;
        var controls = root.Element(Ns + "ControlTotals")!;
        var header = new BillExportHeader(
            ExportId: (string)root.Attribute("exportId")!,
            GeneratedAtUtc: XmlConvert.ToDateTime((string)root.Attribute("generatedAtUtc")!, XmlDateTimeSerializationMode.Utc),
            DeclaredBillCount: XmlConvert.ToInt32((string)controls.Attribute("billCount")!),
            DeclaredTotalAmount: XmlConvert.ToDecimal((string)controls.Attribute("totalAmount")!));

        var bills = root.Elements(Ns + "Bill").Select(ToRecord).ToList();

        if (bills.Count != header.DeclaredBillCount)
            return BillExportFile.Rejected(
                $"Control total mismatch: the header says {header.DeclaredBillCount} bill(s) but the file contains {bills.Count}. " +
                "The file may be truncated or still being written.", header);

        // The schema has already checked every Total is a decimal
        var actualTotal = bills.Sum(b => decimal.Parse(b.Total!, NumberStyles.Number, CultureInfo.InvariantCulture));
        if (actualTotal != header.DeclaredTotalAmount)
            return BillExportFile.Rejected(
                $"Control total mismatch: the header says the bills total {header.DeclaredTotalAmount:0.00} " +
                $"but they add up to {actualTotal:0.00}.", header);

        return new BillExportFile(header, bills, null);
    }

    /// <summary>Copies one Bill element's values, as text, into the payload shape.</summary>
    private static BillRecord ToRecord(XElement bill) => new()
    {
        BillNumber = Value(bill, "BillNumber"),
        MatterId = Value(bill, "MatterId"),
        BillDate = Value(bill, "BillDate"),
        Currency = Value(bill, "Currency"),
        Fees = Value(bill, "Fees"),
        Disbursements = Value(bill, "Disbursements"),
        Tax = Value(bill, "Tax"),
        Total = Value(bill, "Total"),
        AmountPaid = Value(bill, "AmountPaid"),
        Status = Value(bill, "Status"),
        LastModifiedUtc = Value(bill, "LastModifiedUtc")
    };

    /// <summary>A child element's trimmed text, or null if it's missing.</summary>
    private static string? Value(XElement parent, string name) => parent.Element(Ns + name)?.Value.Trim();

    /// <summary>Loads and compiles the schema embedded in this assembly, once.</summary>
    private static XmlSchemaSet LoadSchema()
    {
        using var stream = typeof(BillExportReader).Assembly.GetManifestResourceStream("SyncHub.Core.BillExport.xsd")
                           ?? throw new InvalidOperationException("The embedded BillExport.xsd is missing from SyncHub.Core.");
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var set = new XmlSchemaSet { XmlResolver = null };
        set.Add(Namespace, reader);
        set.Compile();
        return set;
    }
}
