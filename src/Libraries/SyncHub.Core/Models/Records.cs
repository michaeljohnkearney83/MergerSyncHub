namespace SyncHub.Core.Models;

public static class Entities
{
    public const string Client = "Client";
    public const string Matter = "Matter";
    /// <summary>A bill (invoice) from a finance system's export.</summary>
    public const string Bill = "Bill";
}

public static class SourceSystems
{
    public const string FirmA = "FirmA";
    public const string FirmB = "FirmB";
    /// <summary>Firm A's finance system: a nightly XML export of bills, collected over SFTP.</summary>
    public const string FirmABilling = "FirmABilling";
}

/// <summary>
/// A record exactly as read from a source system. RawJson is kept so that a failed
/// record can be stored, corrected by a person, and replayed through the same mapping.
/// SourceModified is in the source system's own time basis and drives the watermark.
/// </summary>
public sealed record SourceRecord(
    string Source,
    string Entity,
    string SourceKey,
    string RawJson,
    DateTime SourceModified);

/// <summary>A client after mapping and validation, ready for stg.Client.</summary>
public sealed record StagedClient(
    string Source,
    string SourceClientKey,
    string ClientName,
    string NormalisedName,
    string? Country,
    string? PostCode,
    DateTime? OpenedOn,
    bool IsActive,
    DateTime SourceModifiedUtc,
    string RawPayload);

/// <summary>A matter after mapping and validation, ready for stg.Matter.</summary>
public sealed record StagedMatter(
    string Source,
    string SourceMatterKey,
    string SourceClientKey,
    string MatterNumber,
    string? Description,
    string? PracticeAreaCode,
    string? FeeEarner,
    DateTime? OpenedOn,
    DateTime? ClosedOn,
    bool IsOpen,
    DateTime SourceModifiedUtc,
    string RawPayload);

/// <summary>
/// A bill after mapping and validation, ready for stg.Bill. MatterSource says which system's matter it
/// belongs to (a finance system bills the matters of its own firm). SourceFile is the export it came in,
/// set by the feed rather than the mapper, and null for a replay.
/// </summary>
public sealed record StagedBill(
    string Source,
    string SourceBillKey,
    string MatterSource,
    string SourceMatterKey,
    string BillNumber,
    DateTime BillDate,
    string Currency,
    decimal FeesAmount,
    decimal DisbursementsAmount,
    decimal TaxAmount,
    decimal TotalAmount,
    decimal AmountPaid,
    string Status,
    DateTime SourceModifiedUtc,
    string? SourceFile,
    string RawPayload);
