using System.Collections;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Management.Common;
using Microsoft.SqlServer.Management.Smo;

internal static class Program
{
    private const string ExpectedDatabase = "databas1_CoCocabs";
    private const string SessionSettings = "SET NOCOUNT ON; SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON; SET ANSI_PADDING ON; SET ANSI_WARNINGS ON; SET ARITHABORT ON; SET CONCAT_NULL_YIELDS_NULL ON; SET NUMERIC_ROUNDABORT OFF;";
    private sealed record Config(string server, string database, string username, string password);
    private sealed class Fingerprint
    {
        public long Rows { get; private set; }
        private BigInteger total;
        public void Add(string batch)
        {
            if (!batch.TrimStart().StartsWith("INSERT ", StringComparison.OrdinalIgnoreCase)) return;
            Rows++;
            total = (total + new BigInteger(SHA256.HashData(Encoding.UTF8.GetBytes(batch.Trim())), true, true)) % (BigInteger.One << 256);
        }
        public string Digest => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Rows + ":" + total.ToString("x"))));
    }
    private static Server Connect(string connection)
    {
        var sql = new SqlConnection(connection);
        var server = new Server(new ServerConnection(sql) { StatementTimeout = 300 });
        foreach (var type in new[] { typeof(Table), typeof(View), typeof(StoredProcedure), typeof(UserDefinedFunction) })
            server.SetDefaultInitFields(type, "IsSystemObject");
        server.ConnectionContext.Connect();
        return server;
    }
    private static Scripter Scripter(Server server, bool schema, bool data, bool dependencies = false)
    {
        var script = new Scripter(server);
        script.PrefetchObjects = false;
        script.Options.ScriptSchema = schema;
        script.Options.ScriptData = data;
        script.Options.WithDependencies = dependencies;
        script.Options.IncludeDatabaseContext = false;
        script.Options.IncludeHeaders = false;
        script.Options.ScriptBatchTerminator = false;
        script.Options.ScriptDrops = false;
        script.Options.ScriptOwner = false;
        script.Options.SchemaQualify = true;
        script.Options.DriAll = false;
        script.Options.DriPrimaryKey = schema;
        script.Options.DriUniqueKeys = schema;
        script.Options.DriChecks = schema;
        script.Options.DriDefaults = schema;
        script.Options.DriForeignKeys = false;
        script.Options.DriIncludeSystemNames = true;
        script.Options.Indexes = schema;
        script.Options.Triggers = false;
        script.Options.NoCollation = false;
        return script;
    }
    private static bool IsSystem(SqlSmoObject item) => item.Properties.Contains("IsSystemObject") && item.Properties["IsSystemObject"].Value is true;
    private static Dictionary<string, string> Inventory(Server server)
    {
        const string sql = "SELECT 'object:'+SCHEMA_NAME(schema_id)+'.'+name AS K,type AS V FROM sys.objects WHERE is_ms_shipped=0 AND type IN('U','V','P','FN','IF','TF','TR','F','PK','UQ','C','D','SN','SO','TT') UNION ALL SELECT 'index:'+SCHEMA_NAME(t.schema_id)+'.'+t.name+'.'+i.name,CONVERT(VARCHAR(10),i.type)+':'+CONVERT(VARCHAR(1),i.is_unique) FROM sys.indexes i JOIN sys.tables t ON t.object_id=i.object_id WHERE t.is_ms_shipped=0 AND i.index_id>0 AND i.is_hypothetical=0";
        var data = server.ConnectionContext.ExecuteWithResults(sql).Tables[0];
        return data.Rows.Cast<System.Data.DataRow>().ToDictionary(r => (string)r[0], r => (string)r[1]);
    }
    private static List<SqlSmoObject> SchemaObjects(Database db)
    {
        var result = new List<SqlSmoObject>();
        var builtins = new HashSet<string>(["dbo", "guest", "sys", "INFORMATION_SCHEMA", "db_owner", "db_accessadmin", "db_securityadmin", "db_ddladmin", "db_backupoperator", "db_datareader", "db_datawriter", "db_denydatareader", "db_denydatawriter"]);
        foreach (Schema schema in db.Schemas) if (!builtins.Contains(schema.Name)) result.Add(schema);
        void Add(IEnumerable items) { foreach (SqlSmoObject item in items) if (!IsSystem(item)) result.Add(item); }
        Add(db.UserDefinedDataTypes); Add(db.UserDefinedTableTypes); Add(db.XmlSchemaCollections);
        Add(db.Sequences); Add(db.UserDefinedFunctions); Add(db.Tables); Add(db.Views); Add(db.StoredProcedures); Add(db.Synonyms);
        return result;
    }
    private static long Write(TextWriter writer, IEnumerable<string> batches, Fingerprint? fingerprint = null)
    {
        long count = 0;
        foreach (var batch in batches)
        {
            if (string.IsNullOrWhiteSpace(batch)) continue;
            fingerprint?.Add(batch); writer.WriteLine(batch); writer.WriteLine("GO"); count++;
        }
        return count;
    }
    private static int VerifyLocal(string name, string manifestPath, string reportPath)
    {
        if (!name.StartsWith("CocoScriptBackupTest_", StringComparison.Ordinal) || !Regex.IsMatch(name, @"^CocoScriptBackupTest_[a-f0-9]{32}$")) throw new ArgumentException("Unsafe local verification target");
        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var local = Connect("Server=lpc:localhost;Database=" + name + ";Integrated Security=true;Encrypt=false;TrustServerCertificate=true;Connect Timeout=15");
        try
        {
            if ((string)local.ConnectionContext.ExecuteScalar("SELECT DB_NAME()") != name) throw new Exception("Local verification context mismatch");
            var expectedInventory = manifest.RootElement.GetProperty("sourceInventory").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);
            var inventory = Inventory(local);
            var missing = expectedInventory.Keys.Except(inventory.Keys).ToArray(); var extra = inventory.Keys.Except(expectedInventory.Keys).ToArray();
            if (missing.Length > 0 || extra.Length > 0 || expectedInventory.Any(kv => inventory[kv.Key] != kv.Value))
            {
                File.WriteAllText(reportPath, JsonSerializer.Serialize(new { status = "schema-mismatch", missing, extra }, new JsonSerializerOptions { WriteIndented = true }));
                return 1;
            }
            var expected = manifest.RootElement.GetProperty("tables");
            var tables = local.Databases[name].Tables.Cast<Table>().Where(t => !t.IsSystemObject).ToArray();
            if (tables.Length != expected.EnumerateObject().Count()) throw new Exception("Table count mismatch");
            var scripter = Scripter(local, false, true); var results = new List<object>(); long total = 0;
            foreach (var table in tables)
            {
                var key = table.Schema + "." + table.Name; var fingerprint = new Fingerprint();
                foreach (var batch in scripter.EnumScript(new SqlSmoObject[] { table })) fingerprint.Add(batch);
                var source = expected.GetProperty(key);
                if (fingerprint.Rows != source.GetProperty("rows").GetInt64() || fingerprint.Digest != source.GetProperty("digest").GetString())
                    throw new Exception("Data mismatch in " + key);
                total += fingerprint.Rows; results.Add(new { table = key, rows = fingerprint.Rows, digest = fingerprint.Digest });
            }
            File.WriteAllText(reportPath, JsonSerializer.Serialize(new { status = "restore-verified", database = ExpectedDatabase, tables = results, total_rows = total, schema_inventory_entries = inventory.Count, verification_time_utc = DateTimeOffset.UtcNow, consistency = "online-best-effort; no transaction-wide snapshot", nightly_schedule_enabled = false }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine("PASS: restored " + tables.Length + " tables; " + total + " rows and all schema/index/constraint entries match the export.");
            return 0;
        }
        finally { local.ConnectionContext.Disconnect(); }
    }
    public static int Main(string[] args)
    {
        if(args.Length==4 && args[0]=="--reorder-archive")
        {
            var metadata=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(File.ReadAllText(args[3]))!;
            var inventory=metadata["sourceInventory"].Deserialize<Dictionary<string,string>>()!;
            var deps=metadata["dependencies"].Deserialize<Dictionary<string,List<string>>>()!;
            var before=new List<string>();var begun=false;
            using(var file=File.OpenRead(args[1])) using(var gzip=new GZipStream(file,CompressionMode.Decompress)) using(var text=new StreamReader(gzip,Encoding.UTF8))
            using(var output=File.Create(args[2])) using(var zipped=new GZipStream(output,CompressionLevel.Optimal)) using(var writer=new StreamWriter(zipped,new UTF8Encoding(false)){NewLine="\n"})
            foreach(var batch in SqlBatches.Read(text))
            {
                if(!begun && Regex.IsMatch(batch,@"^(INSERT\s|SET IDENTITY_INSERT\s|DBCC CHECKIDENT\s)",RegexOptions.IgnoreCase))
                {
                    Write(writer,before.Where(SchemaOrder.IsSchemaDeclaration));
                    Write(writer,SchemaOrder.Order(before.Where(s=>!SchemaOrder.IsSchemaDeclaration(s)),inventory,deps));
                    begun=true;
                }
                if(begun)Write(writer,new[]{batch});else before.Add(batch);
            }
            if(!begun)throw new Exception("No data section found in saved archive");
            metadata["filename"]=JsonSerializer.SerializeToElement(Path.GetFileName(args[2]));
            metadata["bytes"]=JsonSerializer.SerializeToElement(new FileInfo(args[2]).Length);
            using var hashed=File.OpenRead(args[2]);metadata["sha256"]=JsonSerializer.SerializeToElement(Convert.ToHexString(SHA256.HashData(hashed)).ToLowerInvariant());
            metadata["dependencies"]=JsonSerializer.SerializeToElement(deps);
            File.WriteAllText(args[2][..^7]+".manifest.json",JsonSerializer.Serialize(metadata,new JsonSerializerOptions{WriteIndented=true}));
            Console.WriteLine("Saved schema reordered without rereading live data.");return 0;
        }
        var exportOnly = args.Length == 3 && args[0] == "--export-only";
        if(exportOnly) args=args[1..];
        if (args.Length == 4 && args[0] == "--verify-local")
        {
            try { return VerifyLocal(args[1], args[2], args[3]); }
            catch (Exception error) { Console.Error.WriteLine("Local verification failed: " + error.GetType().Name + (error.GetType() == typeof(Exception) ? ": " + error.Message : "")); return 1; }
        }
        if (args.Length == 1 && args[0] == "--self-test")
        {
            var ordered=SchemaOrder.Order(new[]{"CREATE FUNCTION [c].[f]() RETURNS INT AS BEGIN RETURN (SELECT COUNT(*) FROM [c].[t]); END", "CREATE TABLE [c].[t] ([v] INT)", "/* documentation /* nested */ */\n-- module header\nCREATE PROCEDURE legacy AS SELECT 1"},new(){["object:custom.legacy"]="P",["object:c.f"]="FN",["object:c.t"]="U"},new()).ToArray();
            if(Array.FindIndex(ordered,s=>s.StartsWith("CREATE TABLE"))>Array.FindIndex(ordered,s=>s.StartsWith("CREATE FUNCTION")) || !ordered.Any(s=>s.Contains("CREATE PROCEDURE [custom].[legacy]")))throw new Exception("Schema ordering/qualification failed");
            var rejectedCycle=false;
            try { SchemaOrder.Order(new[]{"CREATE TABLE [c].[a] ([v] INT)","CREATE TABLE [c].[b] ([v] INT)"},new(),new(){["c.a"]=new(){"c.b"},["c.b"]=new(){"c.a"}}).ToArray(); } catch(Exception) { rejectedCycle=true; }
            if(!rejectedCycle)throw new Exception("Schema cycle must fail closed");
            const string insert = "INSERT [coco].[Test] ([v]) VALUES (N'first\nGO\r\nsecond''quoted');";
            var batches = SqlBatches.Read(new StringReader(insert + "\r\nGO\n")).ToArray();
            if (batches.Length != 1 || batches[0] != insert) throw new Exception("SQL literal newline preservation failed");
            var a = new Fingerprint(); a.Add(insert); var b = new Fingerprint(); b.Add(insert.Replace("\r\n", "\n"));
            if (a.Digest == b.Digest) throw new Exception("Data fingerprint must preserve literal line endings");
            if (SqlBatches.Read(new StringReader("/* outer\nGO\n/* nested */ */\nGO\nSELECT [GO], N'it''s safe';\nGO\n")).Count() != 2) throw new Exception("SQL comments/quoted identifiers failed");
            Console.WriteLine("PASS: SQL batch parsing preserves mixed literal line endings, embedded GO, escaped quotes, nested comments and exact data fingerprints.");
            return 0;
        }
        Server? source = null, local = null;
        Database? restored = null;
        string phase = "initializing";
        try
        {
            if (args.Length is not (2 or 3)) throw new ArgumentException("Expected config path, output directory and optional prior export to reuse");
            var reuse = args.Length == 3 ? Path.GetFullPath(args[2]) : null;
            var config = JsonSerializer.Deserialize<Config>(File.ReadAllText(args[0]))!;
            if (config.database != ExpectedDatabase) throw new ArgumentException("Unexpected source database");
            var output = Path.GetFullPath(args[1]); Directory.CreateDirectory(output);
            var report = new Dictionary<string, object?> { ["database"] = ExpectedDatabase, ["started_at_utc"] = DateTimeOffset.UtcNow, ["consistency"] = "online-best-effort; no write-blocking transaction or snapshot", ["status"] = "running" };
            var builder = new SqlConnectionStringBuilder { DataSource = config.server, InitialCatalog = config.database, UserID = config.username, Password = config.password, Encrypt = true, TrustServerCertificate = true, ConnectTimeout = 15, ApplicationIntent = ApplicationIntent.ReadOnly, ApplicationName = "CoCo read-only script backup test" };
            phase = "source metadata"; source = Connect(builder.ConnectionString);
            if ((string)source.ConnectionContext.ExecuteScalar("SELECT DB_NAME()") != ExpectedDatabase) throw new Exception("Unexpected source database context");
            var db = source.Databases[ExpectedDatabase] ?? throw new Exception("Database not found");
            var sourceInventory = Inventory(source);
            var dependencies = new Dictionary<string,List<string>>(StringComparer.OrdinalIgnoreCase);
            var dependencyRows = source.ConnectionContext.ExecuteWithResults("SELECT DISTINCT SCHEMA_NAME(o.schema_id)+'.'+o.name,SCHEMA_NAME(r.schema_id)+'.'+r.name FROM sys.sql_expression_dependencies d JOIN sys.objects o ON o.object_id=d.referencing_id JOIN sys.objects r ON r.object_id=d.referenced_id WHERE o.is_ms_shipped=0 AND o.type IN('U','V','FN','IF','TF','TT') AND o.object_id<>r.object_id").Tables[0];
            foreach(System.Data.DataRow row in dependencyRows.Rows) { var key=(string)row[0]; if(!dependencies.TryGetValue(key,out var list)) dependencies[key]=list=new();list.Add((string)row[1]); }
            Console.WriteLine("Connected read-only. Reading schema metadata.");
            var tables = db.Tables.Cast<Table>().Where(t => !t.IsSystemObject).OrderBy(t => t.Schema).ThenBy(t => t.Name).ToArray();
            Console.WriteLine("Enumerated " + tables.Length + " tables.");
            var objects = SchemaObjects(db);
            Console.WriteLine("Enumerated " + objects.Count + " schema objects.");
            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssZ");
            var path = Path.Combine(output, ExpectedDatabase + "_" + stamp + ".sql.gz");
            var partial = path + ".partial";
            var fingerprints = new Dictionary<string, Fingerprint>();
            foreach (var table in tables) fingerprints[table.Schema + "." + table.Name] = new Fingerprint();
            long batches = 0;
            using (var file = File.Create(partial))
            using (var gzip = new GZipStream(file, CompressionLevel.Optimal))
            using (var writer = new StreamWriter(gzip, new UTF8Encoding(false)) { NewLine = "\n" })
            {
                writer.WriteLine("-- CoCo logical schema-and-data export. Restore only into an EMPTY database.");
                writer.WriteLine("-- Online best-effort export; not a transactionally consistent native backup.");
                writer.WriteLine("-- Server logins, SQL Agent jobs and external credentials are not included.");
                Write(writer, new[] { SessionSettings });
                phase = "schema scripting";
                batches += Write(writer, Scripter(source, true, false).EnumScript(objects.OfType<Schema>().Cast<SqlSmoObject>().ToArray()));
                Console.WriteLine("Custom schemas scripted.");
                // The input already contains every user object; do not expand
                // references into objects outside this database's export scope.
                batches += Write(writer, SchemaOrder.Order(Scripter(source, true, false).EnumScript(objects.Where(x => x is not Schema).ToArray()),sourceInventory,dependencies));
                Console.WriteLine("Schema scripted. Exporting " + tables.Length + " tables.");
                Write(writer, new[] { SessionSettings });
                var dataScripter = Scripter(source, false, true);
                if (reuse != null)
                {
                    phase = "reusing prior exported data";
                    using var oldFile = File.OpenRead(reuse);
                    using var oldGzip = new GZipStream(oldFile, CompressionMode.Decompress);
                    using var oldReader = new StreamReader(oldGzip, Encoding.UTF8);
                    foreach (var batch in SqlBatches.Read(oldReader))
                    {
                        var match = Regex.Match(batch, @"^INSERT\s+(?:INTO\s+)?\[([^\]]+)\]\.\[([^\]]+)\]", RegexOptions.IgnoreCase);
                        if (match.Success)
                            batches += Write(writer, new[] { batch }, fingerprints[match.Groups[1].Value + "." + match.Groups[2].Value]);
                        else if (batch.StartsWith("SET IDENTITY_INSERT ", StringComparison.OrdinalIgnoreCase) || batch.StartsWith("DBCC CHECKIDENT ", StringComparison.OrdinalIgnoreCase))
                            batches += Write(writer, new[] { batch });
                    }
                    Console.WriteLine("Reused prior exported INSERT statements without rereading live table data.");
                }
                else foreach (var table in tables)
                {
                    phase = "data " + table.Schema + "." + table.Name;
                    var fingerprint = new Fingerprint();
                    batches += Write(writer, dataScripter.EnumScript(new SqlSmoObject[] { table }), fingerprint);
                    fingerprints[table.Schema + "." + table.Name] = fingerprint;
                    Console.WriteLine("Exported " + phase[5..] + ": " + fingerprint.Rows + " rows");
                }
                phase = "foreign keys and triggers";
                Write(writer, new[] { SessionSettings });
                var post = new List<SqlSmoObject>();
                foreach (var table in tables) { foreach (ForeignKey key in table.ForeignKeys) post.Add(key); foreach (Trigger trigger in table.Triggers) if (!trigger.IsSystemObject) post.Add(trigger); }
                foreach (DatabaseDdlTrigger trigger in db.Triggers) if (!trigger.IsSystemObject) post.Add(trigger);
                if (post.Count > 0) batches += Write(writer, Scripter(source, true, false).EnumScript(post.ToArray()));
            }
            File.Move(partial, path);
            File.WriteAllText(Path.Combine(output, "export-manifest.json"), JsonSerializer.Serialize(new { artifact = path, sourceInventory, tables = fingerprints.ToDictionary(kv => kv.Key, kv => new { rows = kv.Value.Rows, digest = kv.Value.Digest }), restore_verified = false }, new JsonSerializerOptions { WriteIndented = true }));
            if(exportOnly)
            {
                phase="archive validation";
                var reread=fingerprints.Keys.ToDictionary(k=>k,k=>new Fingerprint());
                using(var input=File.OpenRead(path)) using(var zipped=new GZipStream(input,CompressionMode.Decompress)) using(var text=new StreamReader(zipped,Encoding.UTF8))
                foreach(var batch in SqlBatches.Read(text))
                {
                    var match=Regex.Match(batch,@"^INSERT\s+(?:INTO\s+)?\[([^\]]+)\]\.\[([^\]]+)\]",RegexOptions.IgnoreCase);
                    if(match.Success)reread[match.Groups[1].Value+"."+match.Groups[2].Value].Add(batch);
                }
                if(fingerprints.Any(kv=>reread[kv.Key].Rows!=kv.Value.Rows || reread[kv.Key].Digest!=kv.Value.Digest))throw new Exception("Archive data fingerprint mismatch");
                var finalInventory=Inventory(source);
                if(finalInventory.Count!=sourceInventory.Count || sourceInventory.Any(kv=>!finalInventory.TryGetValue(kv.Key,out var value)||value!=kv.Value))throw new Exception("Source schema changed during export");
                using var hashStream=File.OpenRead(path);
                var manifest=new { producer="coco-sql-backup-v1", database=ExpectedDatabase,filename=Path.GetFileName(path),bytes=new FileInfo(path).Length,sha256=Convert.ToHexString(SHA256.HashData(hashStream)).ToLowerInvariant(),verified=true,verification="archive-integrity-and-export-fingerprints; not a nightly restore test",restore_verified=false,consistency="online-best-effort; no transaction-wide snapshot",table_count=tables.Length,total_rows=fingerprints.Values.Sum(f=>f.Rows),schema_inventory_entries=sourceInventory.Count,collation=db.Collation,dependencies,sourceInventory,tables=fingerprints.ToDictionary(kv=>kv.Key,kv=>new { rows=kv.Value.Rows,digest=kv.Value.Digest }),started_at_utc=report["started_at_utc"],completed_at_utc=DateTimeOffset.UtcNow };
                File.WriteAllText(path[..^7]+".manifest.json",JsonSerializer.Serialize(manifest,new JsonSerializerOptions{WriteIndented=true}));
                Console.WriteLine("EXPORT_VERIFIED "+Path.GetFileName(path));return 0;
            }
            Console.WriteLine("Script file generated; starting disposable local restore.");
            phase = "local database creation";
            local = Connect("Server=lpc:localhost;Database=master;Integrated Security=true;Encrypt=false;TrustServerCertificate=true;Connect Timeout=15");
            var name = "CocoScriptBackupTest_" + Guid.NewGuid().ToString("N");
            restored = new Database(local, name) { Collation = db.Collation };
            restored.Create(); local.ConnectionContext.Disconnect();
            local = Connect("Server=lpc:localhost;Database=" + name + ";Integrated Security=true;Encrypt=false;TrustServerCertificate=true;Connect Timeout=15");
            if ((string)local.ConnectionContext.ExecuteScalar("SELECT DB_NAME()") != name) throw new Exception("Restore destination safety check failed");
            restored = local.Databases[name];
            phase = "local script execution";
            using (var file = File.OpenRead(path))
            using (var gzip = new GZipStream(file, CompressionMode.Decompress))
            using (var reader = new StreamReader(gzip, Encoding.UTF8))
                local.ConnectionContext.ExecuteNonQuery(reader.ReadToEnd());
            phase = "restore validation";
            var inventory = Inventory(local);
            if (sourceInventory.Count != inventory.Count || sourceInventory.Any(kv => !inventory.TryGetValue(kv.Key, out var value) || value != kv.Value))
            {
                File.WriteAllText(Path.Combine(output, "inventory-differences.json"), JsonSerializer.Serialize(new { missing = sourceInventory.Keys.Except(inventory.Keys).ToArray(), extra = inventory.Keys.Except(sourceInventory.Keys).ToArray() }));
                throw new Exception("Restored schema/index/constraint inventory differs");
            }
            restored.Refresh(); restored.Tables.Refresh();
            var restoredTables = restored.Tables.Cast<Table>().Where(t => !t.IsSystemObject).ToArray();
            if (restoredTables.Length != tables.Length) throw new Exception("Table count mismatch");
            var result = new List<object>();
            var restoredScripter = Scripter(local, false, true);
            foreach (var table in restoredTables)
            {
                var key = table.Schema + "." + table.Name;
                var fingerprint = new Fingerprint();
                foreach (var batch in restoredScripter.EnumScript(new SqlSmoObject[] { table })) fingerprint.Add(batch);
                var expected = fingerprints[key];
                if (fingerprint.Rows != expected.Rows || fingerprint.Digest != expected.Digest) throw new Exception("Restored data differs: " + key);
                result.Add(new { table = key, rows = fingerprint.Rows, digest = fingerprint.Digest });
            }
            var expectedModules = objects.Count(x => x is StoredProcedure or View or UserDefinedFunction) + tables.Sum(t => t.Triggers.Cast<Trigger>().Count(t => !t.IsSystemObject)) + db.Triggers.Cast<DatabaseDdlTrigger>().Count(t => !t.IsSystemObject);
            var restoredModules = local.ConnectionContext.ExecuteScalar("SELECT COUNT(*) FROM sys.sql_modules WHERE object_id IN (SELECT object_id FROM sys.objects WHERE is_ms_shipped=0)");
            if (Convert.ToInt32(restoredModules) != expectedModules) throw new Exception("Restored module count differs");
            report["status"] = "restore-verified"; report["artifact"] = path; report["compressed_bytes"] = new FileInfo(path).Length;
            report["sha256"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
            report["tables"] = result; report["modules"] = expectedModules; report["script_batches"] = batches;
            report["schema_inventory_entries"] = sourceInventory.Count;
            report["completed_at_utc"] = DateTimeOffset.UtcNow; report["nightly_schedule_enabled"] = false;
            File.WriteAllText(Path.Combine(output, "script-backup-test.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine("PASS: script restored locally; " + tables.Length + " tables and " + expectedModules + " modules, all table row counts/data fingerprints match exported INSERT statements.");
            return 0;
        }
        catch (Exception error)
        {
            var inner = error; while (inner.InnerException != null) inner = inner.InnerException;
            // Never print SQL text/row contents, credentials or connection strings.
            Console.Error.WriteLine("FAILED during " + phase + ": " + error.GetType().Name + "; inner=" + inner.GetType().Name + (inner is SqlException sql ? "; SQL error " + sql.Number : ""));
            if (phase == "schema scripting")
            {
                for (Exception? item = error; item != null; item = item.InnerException)
                {
                    var message = item.Message.Replace("\r", " ").Replace("\n", " ");
                    Console.Error.WriteLine(item.GetType().Name + ": " + message[..Math.Min(300, message.Length)]);
                }
            }
            return 1;
        }
        finally
        {
            if (restored != null && local != null)
            {
                try { var name = restored.Name; local.ConnectionContext.Disconnect(); var admin = Connect("Server=lpc:localhost;Database=master;Integrated Security=true;Encrypt=false;TrustServerCertificate=true"); if (!name.StartsWith("CocoScriptBackupTest_", StringComparison.Ordinal)) throw new Exception("Unexpected cleanup target"); admin.KillDatabase(name); admin.ConnectionContext.Disconnect(); Console.WriteLine("Disposable local restore database removed."); }
                catch { Console.Error.WriteLine("Local test database cleanup requires attention."); }
            }
            source?.ConnectionContext.Disconnect(); local?.ConnectionContext.Disconnect();
        }
    }
}
