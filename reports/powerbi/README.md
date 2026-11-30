# Power BI: Combined Firm Overview

An interactive report on the combined client and matter register: the view leadership wants after a
merger ("how many shared clients do we have?", "what does the combined practice mix look like?"),
plus a data-quality page showing the integration is under control.

The **semantic model is built** and committed as a Power BI project (`MergerSyncHub.pbip`). The model is stored
as text (TMDL) under `MergerSyncHub.SemanticModel/definition/`, so every table, relationship, measure and
security rule can be read and reviewed in a diff. The **report pages** are designed by hand in Power BI
Desktop (section 4).

---

## 1. Open it

1. Make sure SQL Server is running and the reporting login exists (`REPORTING_SQL_PASSWORD` in `.env`, then
   `docker compose up -d` or `database\setup.ps1`; see the main README).
2. Open **`reports/powerbi/MergerSyncHub.pbip`** in Power BI Desktop.
3. **Home → Refresh.** When asked for credentials for `localhost,14333;SyncHub`, choose **Database** and enter
   `synchub_reporting` with the password from `.env`. Power BI keeps credentials in your Windows profile,
   never in these files.

To point at another server, change the `SqlServer` / `SqlDatabase` parameters (**Transform data → Edit parameters**).

| Login | Can do | Can't do |
|---|---|---|
| `synchub_reporting` (`database/07_reporting_login.sql`) | Read the `rpt` schema; run the two SSRS procedures | Read `core`/`ops`, write anything, reload the reporting tables |

## 2. What's in the model

**Import mode.** The data is small and changes every few minutes, so a scheduled refresh is fine and every DAX
feature is available. DirectQuery makes sense when data must be live or is too big to import.

**Star schema.** Dimensions filter facts, single direction:

| From (many)                     | To (one)                    | Active | Notes |
|---------------------------------|-----------------------------|--------|-------|
| `FactMatter[OpenedDateKey]`     | `DimDate[DateKey]`          | Yes    | |
| `FactMatter[ClosedDateKey]`     | `DimDate[DateKey]`          | **No** | switched on by `Matters Closed` (`USERELATIONSHIP`) |
| `FactMatter[ClientKey]`         | `DimClient[ClientKey]`      | Yes    | |
| `FactMatter[FirmKey]`           | `DimFirm[FirmKey]`          | Yes    | |
| `FactMatter[PracticeAreaKey]`   | `DimPracticeArea[PracticeAreaKey]` | Yes | |
| `FactDataQualityDaily[FirmKey]` | `DimFirm[FirmKey]`          | Yes    | |

- `DimDate` is marked as the date table; month names sort by month number; key columns are hidden.
- `UserFirmAccess` is hidden and unrelated: only the security role reads it.
- Model settings: **implicit measures off** (report builders use the defined measures, not raw columns) and
  **auto date/time off** (`DimDate` does that job, without a hidden date table per date column).

**17 measures** in `_Measures` ([`_Measures.tmdl`](MergerSyncHub.SemanticModel/definition/tables/_Measures.tmdl)),
in three display folders: **Volume** (matters, open, opened/closed, financial YTD, vs prior year, days open),
**Clients** (records, unique after de-duplication, duplicate %, shared across both firms, top client) and
**Data quality** (unmapped, latest exceptions and duplicate reviews, a 0-100 score). Each has a description.

Two measures differ from a first draft, for reasons worth knowing:
- **Client counts respect the firm filter.** `DimClient` has no relationship to `DimFirm` (firm reaches matters only),
  so a plain `DISTINCTCOUNT` showed every client under every firm. `Client Records` and `Unique Clients` apply the
  firm through `DimClient[Source]` with `TREATAS`.
- **Financial YTD doesn't use `TOTALYTD(..., "31/3")`.** That year-end string is read through the model's culture
  (`en-US` here), where `31/3` isn't a date. The measure uses `DimDate[FinancialYear]` instead, so it works in any locale.
- **Financial YTD stops at today.** It first took "up to" as the last date in the filter context. When `DimDate`
  became a rolling calendar kept two years ahead, that meant FY2028/29 with no filters applied, and the card went blank.
  It now uses the earlier of that date and `TODAY()`. Found while building the overview page, and checked against SQL
  (4,444 matters opened in FY2026/27 to date; 5,031 for FY2025/26 when that year is selected).

## 3. Row-level security

Role **`FirmAccess`** restricts each user to the legacy firms listed for them in `UserFirmAccess`, which the risk
team would maintain. It filters both `DimFirm` (which flows to every fact) and `DimClient` (so the other firm's
client list isn't visible either):

```dax
[Source]
    IN CALCULATETABLE (
        VALUES ( UserFirmAccess[Source] ),
        UserFirmAccess[UserPrincipalName] = USERPRINCIPALNAME ()
    )
```

**Test it:** Modeling → **View as** → tick `FirmAccess` and **Other user**:

| User | Sees | Matters | Clients |
|---|---|---|---|
| `uk.partner@example.com` | Firm A | 75,219 | 376 |
| `us.partner@example.com` | Firm B | 5,039 | 256 |
| `coo@example.com` | both | 80,258 | 632 |
| anyone not listed | nothing | – | – |

(Figures from the demo data on 26 Nov 2026; they grow as the worker syncs.)

> In a law firm, RLS ties into **ethical walls**: information barriers that stop a team seeing a
> client's matters when there's a conflict. The pattern is the same (a security table maintained by
> the conflicts or risk team, applied with a DAX filter), with matter-level rather than firm-level rows.

## 4. Pages (build in Power BI Desktop)

Two pages, built by hand: about 45 minutes the first time. Everything you need is already in the model; you're only
placing visuals. Menu names are from current Power BI Desktop; if one has moved, the search box at the top finds it.

**Before you start**
- Open **`MergerSyncHub.pbip`**, not the `.pbix` next to it. Ctrl+S saves whichever file is open, and only the
  `.pbip` is in Git.
- **Home → Refresh** (section 1), so the visuals show current data.
- You'll use three panes on the right: **Visualizations** (choose a visual, then **Build visual** to drop fields into
  its wells, or **Format visual** to style it), **Data** (the tables and the `_Measures` folders) and **Filters**.
- Every number comes from a **measure** in `_Measures`. This model has *implicit measures* switched off, so dragging a
  raw numeric column into a chart's values won't work. That's deliberate: everyone uses the same tested calculation.

### Page 1: Combined Firm Overview

1. **Name the page.** Double-click the **Page 1** tab at the bottom and type `Combined Firm Overview`.
2. **Title.** **Insert → Text box**, type `Combined Firm Overview`, size about 20, and place it across the top.
3. **Four headline cards.** Click an empty part of the canvas, then **Card** in Visualizations. In Data, open
   **`_Measures` → Clients** and drag **Unique Clients** onto the card's **Fields** well. Resize it to a small box.
   Copy and paste the card (Ctrl+C, Ctrl+V) three times. On each copy, remove the field and drag in another measure:
   **Shared Clients (Both Firms)**, **Open Matters** and **Matters Opened YTD (Financial)**.
   Line the four cards up under the title (**Format → Align → Distribute horizontally**).
   *Shared Clients* shows blank until a data steward confirms a cross-firm duplicate in the dashboard and the
   reporting tables reload (every 5 minutes).
4. **Three slicers** down the left. **Slicer** visual, then the field:
   - `DimFirm` → **FirmName**. In **Format visual → Slicer settings**, choose **Tile** style for two buttons.
   - `DimDate` → **FinancialYear**, as a **Dropdown**.
   - `DimClient` → **Country**, as a **Dropdown**.
5. **Practice mix bar chart.** **Clustered bar chart**:
   - **Y-axis:** `DimPracticeArea` → **PracticeArea**
   - **X-axis:** `_Measures` → **Total Matters**
   - **Legend:** `DimFirm` → **FirmName**

   Sort it biggest first (the visual's **…** menu → **Sort axis → Total Matters**, descending).
   It shows how the two firms' practices complement each other, and the **Unmapped** bar is what the dashboard's
   Mappings tab fixes.
6. **Trend line chart.** **Line chart**:
   - **X-axis:** `DimDate` → **YearMonth** (text like `2026-11`, so it sorts in order)
   - **Y-axis:** **Matters Opened**
   - **Legend:** **FirmName**

   Then **…** → **Sort axis → YearMonth**, ascending.
7. **Top 20 clients table.** **Table**, with columns `DimClient` → **MasterClientName**, `DimClient` →
   **GroupSpansFirms** and **Total Matters**. To limit it to the top 20: in the **Filters** pane, under *Filters on
   this visual*, expand **MasterClientName** → **Filter type: Top N** → **Show items: Top 20**, then drag
   **Total Matters** into **By value** → **Apply filter**.
   `MasterClientName` is the de-duplicated client: a confirmed duplicate pair counts once, across both firms.
8. **Try the interactions.** Click a bar for one practice area: the cards, the line and the table all filter to it
   (cross-filtering). Click it again to clear. To stop a visual reacting, select the bar chart, then
   **Format → Edit interactions**, and click the ⊘ icon on the visual that should ignore it.
9. **Check one number against SQL.** With no slicers set, **Total Matters** (hover over the bars and add them up, or
   add a fifth card temporarily) should match:
   ```sql
   SELECT COUNT(*) FROM rpt.FactMatter;   -- as synchub_reporting
   ```
   Checking a headline figure against the source is how the client-count bug in section 2 was found.
10. **Test row-level security on the page.** **Modeling → View as** → tick **FirmAccess** and **Other user** →
    `uk.partner@example.com` → **OK**. The page now shows Firm A only: the slicer has one firm, the bars one colour.
    Try `us.partner@example.com`, then **Stop viewing**.

### Page 2: Data Quality

Add a page with the **+** next to the tabs, and name it `Data Quality`.

1. **Four cards** (from `_Measures` → **Data quality**): **Data Quality Score**, **Open Exceptions (Latest)**,
   **Pending Duplicate Reviews (Latest)** and **Unmapped Matters %**.
2. **Exceptions over time.** **Line chart**:
   - **X-axis:** `FactDataQualityDaily` → **SnapshotDate**
   - **Y-axis:** **Open Exceptions (Latest)**
   - **Legend:** `DimFirm` → **FirmName**

   Why the *Latest* measure works per day: the table is a daily **snapshot**, so its rows must never be summed across
   days. On a date axis each point is one day, and "latest" within one day is that day. The chart fills in as the
   worker runs over several days.
3. **Practice-area matrix.** **Matrix**: **Rows** `DimPracticeArea` → **PracticeArea**, **Columns** `DimFirm` →
   **FirmName**, **Values** **Total Matters**. Then **Format visual → Cell elements → Background colour → On**, so the
   big numbers stand out. The **Unmapped** row is exactly what the dashboard's Mappings tab fixes: map a code there,
   wait for the reporting refresh, then **Home → Refresh** and watch the row shrink.

### Save and see the change in Git

**Ctrl+S.** The pages are saved as text in the `MergerSyncHub.Report` folder next to the model, so `git status`
shows the report as changed files that can be reviewed and committed like code.

## 5. Publish and refresh

- Publish to a workspace. Because SQL Server is on-premises, the service needs an
  **on-premises data gateway** to refresh. Install it, add the `SyncHub` data source with the
  `synchub_reporting` login, and schedule the refresh.
- Assign users to the `FirmAccess` role in the semantic model's **Security** settings. RLS only applies to
  users with Viewer access; workspace Admins, Members and Contributors bypass it.

---

## Talking points

- **Star schema over one flat table:** smaller model, simpler DAX, faster visuals, and the same
  dimensions serve every fact.
- **Master client:** confirmed duplicates share a `MasterClientKey`, so "unique clients" is correct across
  both firms without deleting any source record. The grouping handles chains (A=B, B=C) in SQL.
- **Practice area mapping at load time:** matters keep their raw department code, so fixing a mapping
  corrects historical reporting on the next refresh, with no re-sync needed.
- **Snapshot measures:** `FactDataQualityDaily` is a daily snapshot, so it must not be summed across
  dates. The "Latest" measures take the most recent day.
- **Model as code (PBIP/TMDL):** the model is reviewed like code, and a measure change shows as a one-line diff.
- **Least privilege:** Power BI reads through a login that can see only the reporting schema.
- **Verified against the source:** every headline figure was checked against SQL with the same login, which is
  how the client-count bug above was found.
