/*
    linked_server_openquery.sql
    How SQL Server queries another system through a LINKED SERVER, and when to use OPENQUERY.

    The scenario: reporting copies a legacy case management system's data into SQL Server overnight, through a
    linked server over ODBC, so that management reports never slow the live system down. The question is how much
    data crosses the link for each query.

    The demo loops back to FirmA_Legacy on this same server, standing in for the case management system. SQL Server
    on Linux (the Docker container) can only link to SQL Server, through the MSOLEDBSQL provider. Against a real
    ODBC source on Windows the linked server would use MSDASQL and a DSN instead (shown commented out below), and the
    lessons hold even more strongly, because ODBC drivers tell SQL Server less about what the source can do.

    Run (prints how many rows each remote step returned):
        sqlcmd -S "localhost,14333" -U sa -P '<pw>' -C -I -W -i database\perf\linked_server_openquery.sql
    or open it in SSMS / Azure Data Studio with "Include Actual Execution Plan" and look at the Remote Query and
    Remote Scan operators' Actual Number of Rows.

    Measured on the demo data (75,436 matters; fee earner JSM has 7,675):
        A. four-part name, plain filter          ->      1 row crossed  (SQL Server sent the whole query, COUNT included)
        B. four-part name, local function filter -> 75,436 rows crossed (every row, filtered locally: about 7x slower
                                                                          even on a loopback with no network)
        C. OPENQUERY                             ->  7,675 rows crossed (the query runs at the source, as written)

    The lesson: SQL Server pushes a filter across the link only when it can translate it for the source. A local
    function, a local CLR type, a collation it can't match, or an ODBC driver that doesn't advertise the capability
    makes it fetch the whole table and filter on this side. OPENQUERY (or EXEC ... AT) guarantees the work happens
    at the source. It's the same principle as the sync's Firm A extract: filter at the source, move only what you need.

    Re-runnable: drops and recreates the linked server, and removes everything it created at the end.
*/
SET QUOTED_IDENTIFIER ON;
SET NOCOUNT ON;
USE tempdb;   -- the demo's helper function lives here and is dropped at the end
GO

/* ---------------------------------------------------------------- 1. Create the linked server */
IF EXISTS (SELECT 1 FROM sys.servers WHERE name = N'CASEMGMT')
    EXEC sp_dropserver @server = N'CASEMGMT', @droplogins = 'droplogins';

EXEC sp_addlinkedserver
     @server     = N'CASEMGMT',          -- the name queries use
     @srvproduct = N'',
     @provider   = N'MSOLEDBSQL',        -- SQL Server's own OLE DB driver
     @datasrc    = N'localhost',         -- this server: the demo loops back to FirmA_Legacy
     @provstr    = N'TrustServerCertificate=yes';

/* Against an ODBC source on Windows (e.g. a case management system's database), it would be:
EXEC sp_addlinkedserver @server = N'CASEMGMT', @srvproduct = N'', @provider = N'MSDASQL', @datasrc = N'CaseMgmtDSN';
   The DSN is set up in the 64-bit ODBC Data Source Administrator on the SQL Server machine (its bitness must
   match SQL Server's, or you get "Cannot initialize the data source object"). */

-- Who the linked server signs in as. Here: the caller's own login (fine for a demo). In production, map to a
-- dedicated read-only account, because anyone allowed to use the linked server acts as that account:
--   EXEC sp_addlinkedsrvlogin @rmtsrvname = N'CASEMGMT', @useself = 'FALSE', @rmtuser = N'report_reader', @rmtpassword = N'...';
EXEC sp_addlinkedsrvlogin @rmtsrvname = N'CASEMGMT', @useself = 'TRUE';

-- Needed for EXEC ... AT (section 4)
EXEC sp_serveroption @server = N'CASEMGMT', @optname = 'rpc out', @optvalue = 'true';
GO

-- A local function, standing in for any logic the remote side can't run (business rules, CLR, lookups)
CREATE OR ALTER FUNCTION dbo.fn_IsMyTeam (@FeeEarner varchar(10)) RETURNS bit
AS
BEGIN
    RETURN CASE WHEN @FeeEarner IN ('JSM') THEN 1 ELSE 0 END;
END;
GO

/* ---------------------------------------------------------------- 2. Three ways to ask the same question */
-- "How many matters does fee earner JSM have?" STATISTICS PROFILE prints each plan operator with its row count:
-- look for the Remote Query / Remote Scan line in each.
SET STATISTICS PROFILE ON;

-- A. Four-part name, plain filter: SQL Server can translate it, so it sends the whole query to the source.
SELECT COUNT(*) AS A_FourPart_PlainFilter
FROM CASEMGMT.FirmA_Legacy.dbo.MATTER
WHERE FEE_EARNER = 'JSM';

-- B. Four-part name, filter that only this server understands: every row crosses the link, then it's filtered here.
SELECT COUNT(*) AS B_FourPart_LocalFunction
FROM CASEMGMT.FirmA_Legacy.dbo.MATTER
WHERE dbo.fn_IsMyTeam(FEE_EARNER) = 1;

-- C. OPENQUERY: the text inside is run by the source, exactly as written. Only the results come back.
SELECT COUNT(*) AS C_OpenQuery
FROM OPENQUERY(CASEMGMT, 'SELECT MATTER_ID FROM FirmA_Legacy.dbo.MATTER WHERE FEE_EARNER = ''JSM''');

SET STATISTICS PROFILE OFF;
GO

/* ---------------------------------------------------------------- 3. The catch with OPENQUERY: no parameters */
-- OPENQUERY only takes a literal string, so a nightly incremental copy ("changed since last night") tempts people
-- into building the string by concatenation. That's SQL injection waiting to happen, and quotes must be doubled:
--     DECLARE @sql nvarchar(max) = N'SELECT * FROM OPENQUERY(CASEMGMT, ''SELECT ... WHERE LAST_MODIFIED >= '''''
--                                  + CONVERT(nvarchar(30), @Since, 126) + N''''''')';   -- don't
-- Prefer section 4.

/* ---------------------------------------------------------------- 4. EXEC ... AT: runs at the source, with parameters */
-- The nightly incremental copy, done safely: ? placeholders are real parameters, so there is no string building.
-- It needs 'rpc out' on the linked server (set above).
DECLARE @Since datetime = DATEADD(DAY, -7, (SELECT MAX(LAST_MODIFIED) FROM FirmA_Legacy.dbo.MATTER));
DECLARE @Changed TABLE (MatterId int NOT NULL, FeeEarner varchar(10) NULL, LastModified datetime NOT NULL);

INSERT @Changed (MatterId, FeeEarner, LastModified)
EXEC ('SELECT MATTER_ID, FEE_EARNER, LAST_MODIFIED FROM FirmA_Legacy.dbo.MATTER WHERE LAST_MODIFIED >= ?', @Since) AT CASEMGMT;

SELECT D_ExecAt_ChangedInLastWeek = COUNT(*), Since = @Since FROM @Changed;
GO

/* ---------------------------------------------------------------- 5. When it goes wrong (third-line support) */
-- * "Could not find server 'X' in sys.servers"          -> the linked server isn't defined here (SELECT * FROM sys.servers).
-- * "Cannot initialize the data source object"           -> ODBC driver or DSN missing, or 32-bit DSN with 64-bit SQL Server.
-- * "Login failed" / "Access denied" through the link     -> check sp_addlinkedsrvlogin mappings (sys.linked_logins).
-- * A report is suddenly slow                             -> look for Remote Scan returning the whole table (section 2, B).
-- * Dates or decimals look wrong in reports               -> type mapping across the provider; convert explicitly at the source.
-- * The live system slows down during the day             -> the copy (or a report) is running against it in working hours.
-- Test a linked server without running a query:  EXEC sp_testlinkedserver N'CASEMGMT';

/* ---------------------------------------------------------------- 6. Tidy up */
DROP FUNCTION IF EXISTS dbo.fn_IsMyTeam;
EXEC sp_dropserver @server = N'CASEMGMT', @droplogins = 'droplogins';
GO
