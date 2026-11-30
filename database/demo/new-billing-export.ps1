<#
    Writes a sample Firm A finance bill export into the local SFTP server's incoming folder (./sftp/incoming),
    the way the finance system would: written as *.tmp first, then renamed to *.xml when complete, so the
    billing feed never picks up a half-written file.

    The worker's billing feed loads it on its next cycle (BillingFeed:Enabled must be true) and moves it to
    ./sftp/archive, or to ./sftp/failed if the file is rejected.

    Examples (from the repository root):
        .\database\demo\Get-SampleBilling-export.ps1                         # 20 good bills
        .\database\demo\Get-SampleBilling-export.ps1 -Bills 50 -IncludeBadBills
        .\database\demo\Get-SampleBilling-export.ps1 -BreakControlTotals     # the whole file is rejected

    -IncludeBadBills adds three bills that become dead letters while the rest load: one whose total doesn't
    add up, one in an unsupported currency, and one for a matter that isn't in the hub (an orphan).
#>
[CmdletBinding()]
param(
    [ValidateRange(1, 10000)][int]$Bills = 20,
    [switch]$IncludeBadBills,
    [switch]$BreakControlTotals,
    [string]$OutputFolder = (Join-Path $PSScriptRoot "..\..\sftp\incoming")
)

$ErrorActionPreference = "Stop"
$ns = "urn:synchub:finance:bills:v1"
$now = [DateTime]::UtcNow
$invariant = [Globalization.CultureInfo]::InvariantCulture
$random = New-Object System.Random

function Format-Money([decimal]$value) { $value.ToString("0.00", $invariant) }

function Get-SampleBill([int]$index, [string]$matterId, [string]$currency = "GBP", [switch]$WrongTotal) {
    # Firm A's matters have ids from 1 upwards (about 75,000), so ids up to 5,000 always exist
    $fees = [decimal]::Round([decimal]($random.Next(50000, 2000000)) / 100, 2)
    $disbursements = [decimal]::Round([decimal]($random.Next(0, 100000)) / 100, 2)
    $tax = [decimal]::Round(($fees + $disbursements) * 0.20, 2)   # VAT at 20%
    $total = $fees + $disbursements + $tax
    $status, $paid = switch ($random.Next(0, 3)) {
        0 { "Issued", [decimal]0 }
        1 { "PartPaid", [decimal]::Round($total / 2, 2) }
        default { "Paid", $total }
    }
    if ($WrongTotal) { $total += 10 }   # breaks fees + disbursements + tax = total

    [pscustomobject]@{
        BillNumber = "FA-{0}-{1:D4}" -f $now.ToString("yyyyMMdd", $invariant), $index
        MatterId = $matterId
        BillDate = $now.AddDays(-$random.Next(0, 30)).ToString("yyyy-MM-dd", $invariant)
        Currency = $currency
        Fees = $fees; Disbursements = $disbursements; Tax = $tax; Total = $total; AmountPaid = $paid
        Status = $status
        LastModifiedUtc = $now.ToString("yyyy-MM-ddTHH:mm:ssZ", $invariant)
    }
}

$list = for ($i = 1; $i -le $Bills; $i++) { Get-SampleBill $i ([string]$random.Next(1, 5000)) }
if ($IncludeBadBills) {
    $list += Get-SampleBill ($Bills + 1) "42" -WrongTotal            # BillTotalMismatch
    $list += Get-SampleBill ($Bills + 2) "43" -currency "JPY"        # UnsupportedCurrency
    $list += Get-SampleBill ($Bills + 3) "9999999"                   # OrphanBill: no such matter in the hub
}

$declaredCount = $list.Count
$declaredTotal = ($list | Measure-Object -Property Total -Sum).Sum
if ($BreakControlTotals) { $declaredCount += 1 }   # as if the transfer lost the last bill

$exportId = "FIN-" + $now.ToString("yyyyMMddHHmmss", $invariant)
$settings = New-Object System.Xml.XmlWriterSettings
$settings.Indent = $true
$settings.Encoding = New-Object System.Text.UTF8Encoding $false

New-Item -ItemType Directory -Force -Path $OutputFolder | Out-Null
$final = Join-Path (Resolve-Path $OutputFolder) "bills-$($now.ToString('yyyyMMdd-HHmmss', $invariant)).xml"
$temp = "$final.tmp"

$writer = [System.Xml.XmlWriter]::Create($temp, $settings)
try {
    $writer.WriteStartElement("BillExport", $ns)
    $writer.WriteAttributeString("exportId", $exportId)
    $writer.WriteAttributeString("generatedAtUtc", $now.ToString("yyyy-MM-ddTHH:mm:ssZ", $invariant))
    $writer.WriteAttributeString("system", "Firm A Finance")
    $writer.WriteStartElement("ControlTotals", $ns)
    $writer.WriteAttributeString("billCount", [string]$declaredCount)
    $writer.WriteAttributeString("totalAmount", (Format-Money $declaredTotal))
    $writer.WriteEndElement()
    foreach ($bill in $list) {
        $writer.WriteStartElement("Bill", $ns)
        foreach ($field in "BillNumber", "MatterId", "BillDate", "Currency") { $writer.WriteElementString($field, $ns, $bill.$field) }
        foreach ($field in "Fees", "Disbursements", "Tax", "Total", "AmountPaid") { $writer.WriteElementString($field, $ns, (Format-Money $bill.$field)) }
        foreach ($field in "Status", "LastModifiedUtc") { $writer.WriteElementString($field, $ns, $bill.$field) }
        $writer.WriteEndElement()
    }
    $writer.WriteEndElement()
}
finally {
    $writer.Dispose()
}

# Rename only when complete: the feed ignores *.tmp
Move-Item -Path $temp -Destination $final
Write-Host "Wrote $final ($($list.Count) bills, export $exportId)" -ForegroundColor Green
if ($IncludeBadBills) { Write-Host "  includes 3 bills that will become dead letters (total mismatch, JPY, orphan matter)" -ForegroundColor Yellow }
if ($BreakControlTotals) { Write-Host "  control totals deliberately wrong: the whole file will be rejected" -ForegroundColor Yellow }
