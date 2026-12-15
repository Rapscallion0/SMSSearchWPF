using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Data;
using Microsoft.Data.SqlClient;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using SMS_Search.Services;
using SMS_Search.Utils;

[assembly: InternalsVisibleTo("SMSSearch.Tests")]

namespace SMS_Search.Data
{
    public class DataRepository : IDataRepository
    {
        public const int DefaultQueryTimeoutSeconds = 120;

        private readonly ILoggerService _logger;
        private readonly ISettingsRepository? _settingsRepository;

        public DataRepository(ILoggerService logger, ISettingsRepository? settingsRepository = null)
        {
            _logger = logger;
            _settingsRepository = settingsRepository;
        }

        internal int GetQueryCommandTimeout()
        {
            string? raw = _settingsRepository?.GetValue(AppSettings.Sections.Connection, AppSettings.Keys.QueryTimeoutSeconds);
            if (int.TryParse(raw, out int seconds) && seconds >= 0)
            {
                return seconds;
            }
            return DefaultQueryTimeoutSeconds;
        }

        private static readonly HashSet<string> SafeStringTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "char", "nchar", "varchar", "nvarchar", "text", "ntext", "sysname"
        };

        private static readonly Regex CreateMacroRegex = new Regex(
            @"@CREATE\s*\(\s*([^,]+)\s*,",
            RegexOptions.Compiled);

        private static readonly Regex CreateViewNameRegex = new Regex(
            @"CREATE\s+VIEW\s+([^\s]+)\s+AS",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex CreateViewFullRegex = new Regex(
            @"CREATE\s+VIEW\s+(?:\[?[a-zA-Z0-9_]+\]?)\s+AS\s+SELECT\s+(.+?)\s+FROM\s+\[?([a-zA-Z0-9_]+)\]?",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex CreateViewFilterRegex = new Regex(
            @"^(?<prefix>CREATE\s+VIEW\s+(?:\[?[a-zA-Z0-9_]+\]?)\s+AS\s+SELECT\s+)(?<cols>.+?)(?<suffix>\s+FROM\s+\[?[a-zA-Z0-9_]+\]?.*)$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        private static readonly Regex CreateViewReconstructRegex = new Regex(
            @"(CREATE\s+VIEW\s+(?:\[?[a-zA-Z0-9_]+\]?)\s+AS\s+SELECT\s+).+?(\s+FROM\s+\[?[a-zA-Z0-9_]+\]?)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex InsertTableNameRegex = new Regex(
            @"INSERT\s+(?:INTO\s+)?(?:\[(?<name>[^\]]+)\]|(?<name>[^\s\(\[]+))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex InsertColumnListRegex = new Regex(
            @"INSERT\s+(?:INTO\s+)?(?:\[[^\]]+\]|[^\s\(]+)\s*\((.*?)\)\s*VALUES",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex JulianDateLiteralRegex = new Regex(
            @"^'(\d{4})(\d{3})(?:\s+(\d{2}:\d{2}:\d{2}(?:\.\d+)?))?'$",
            RegexOptions.Compiled);

        private static readonly Regex DateMacroRegex = new Regex(
            @"'(@DSS[F\+\-]?\d*|@DSW[DF\+\-]?\d*)(?:\s+([^']+))?'",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public string GetConnectionString(string server, string database, string? user, string? pass)
        {
            var builder = new SqlConnectionStringBuilder
            {
                DataSource = server ?? "",
                InitialCatalog = database ?? "",
                PersistSecurityInfo = false,
                Encrypt = false,
                Pooling = false
            };

            if (string.IsNullOrEmpty(user))
            {
                builder.IntegratedSecurity = true;
            }
            else
            {
                builder.IntegratedSecurity = false;
                builder.UserID = user;
                builder.Password = pass ?? "";
            }

            return builder.ConnectionString;
        }

        public async Task<bool> TestConnectionAsync(string server, string database, string? user, string? pass, CancellationToken cancellationToken = default)
        {
            try
            {
                using (var conn = new SqlConnection(GetConnectionString(server, database, user, pass)))
                {
                    await conn.OpenAsync(cancellationToken);
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        public async Task<DataTable> ExecuteQueryAsync(string server, string database, string? user, string? pass, string sql, object? parameters = null, CancellationToken cancellationToken = default)
        {
            using (var conn = new SqlConnection(GetConnectionString(server, database, user, pass)))
            {
                await conn.OpenAsync(cancellationToken);
                var cmdDef = new CommandDefinition(sql, parameters, commandTimeout: GetQueryCommandTimeout(), cancellationToken: cancellationToken);
                using (var reader = await conn.ExecuteReaderAsync(cmdDef))
                {
                    var dt = new DataTable();
                    dt.Load(reader);
                    return dt;
                }
            }
        }

        public async Task<BoundedQueryResult> ExecuteQueryBoundedAsync(
            string server,
            string database,
            string? user,
            string? pass,
            string sql,
            object? parameters = null,
            int maxRows = 100_000,
            CancellationToken cancellationToken = default)
        {
            int timeout = GetQueryCommandTimeout();
            using var conn = new SqlConnection(GetConnectionString(server, database, user, pass));
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

            using var cmd = new SqlCommand(sql, conn) { CommandTimeout = timeout };
            if (parameters is DynamicParameters dp)
            {
                foreach (var name in dp.ParameterNames)
                {
                    var val = dp.Get<object>(name);
                    cmd.Parameters.AddWithValue(name, val ?? DBNull.Value);
                }
            }

            using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            int fieldCount = reader.FieldCount;
            var schemaTable = new DataTable();
            var dataTable = new DataTable();
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < fieldCount; i++)
            {
                string rawName = reader.GetName(i);
                string baseName = string.IsNullOrWhiteSpace(rawName) ? $"Column{i + 1}" : rawName;
                string colName = baseName;
                int suffix = 1;
                while (!usedNames.Add(colName))
                {
                    colName = $"{baseName}{suffix++}";
                }

                Type fieldType = reader.GetFieldType(i) ?? typeof(object);
                string sqlType = reader.GetDataTypeName(i);

                var schemaCol = new DataColumn(colName, fieldType);
                schemaCol.ExtendedProperties["SqlType"] = sqlType;
                schemaTable.Columns.Add(schemaCol);

                var dataCol = new DataColumn(colName, fieldType);
                dataCol.ExtendedProperties["SqlType"] = sqlType;
                dataTable.Columns.Add(dataCol);
            }

            dataTable.BeginLoadData();
            bool exceededCap = false;
            int rowCount = 0;
            var rowBuffer = new object[fieldCount];

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (rowCount >= maxRows)
                {
                    exceededCap = true;
                    try
                    {
                        cmd.Cancel();
                    }
                    catch
                    {
                    }
                    break;
                }

                reader.GetValues(rowBuffer);
                dataTable.Rows.Add(rowBuffer);
                rowCount++;
            }

            if (exceededCap)
            {
                dataTable.EndLoadData();
                dataTable.Dispose();
                _logger.LogInfo("Custom SQL exceeded row cap ({RowCap}); falling back to server-side paging.", maxRows);
                return new BoundedQueryResult(new DataTable(), schemaTable, ExceededRowCap: true);
            }

            dataTable.EndLoadData();
            _logger.LogInfo("Custom SQL materialized in single pass. Rows: {Count}", rowCount);
            return new BoundedQueryResult(dataTable, schemaTable, ExceededRowCap: false);
        }

        public async Task<int> GetQueryCountAsync(string server, string database, string? user, string? pass, string sql, object? parameters, string? filter = null, CancellationToken cancellationToken = default)
        {
            int timeout = GetQueryCommandTimeout();
            string finalSql = ApplyFilter(sql, filter);
            string countSql = $"SELECT COUNT(*) FROM ({finalSql}) AS _CountQ";

            try
            {
                using (var conn = new SqlConnection(GetConnectionString(server, database, user, pass)))
                {
                    await conn.OpenAsync(cancellationToken);
                    var cmdDef = new CommandDefinition(countSql, parameters, commandTimeout: timeout, cancellationToken: cancellationToken);

                    int count = 0;
                    try
                    {
                        count = await conn.ExecuteScalarAsync<int>(cmdDef);
                    }
                    catch (SqlException ex) when (ex.Number == 1033)
                    {
                        bool countedWithoutOrderBy = false;
                        if (TryStripTrailingOrderBy(sql, out string strippedSql))
                        {
                            try
                            {
                                string strippedFinalSql = ApplyFilter(strippedSql, filter);
                                string strippedCountSql = $"SELECT COUNT(*) FROM ({strippedFinalSql}) AS _CountQ";
                                var strippedCmdDef = new CommandDefinition(strippedCountSql, parameters, commandTimeout: timeout, cancellationToken: cancellationToken);
                                count = await conn.ExecuteScalarAsync<int>(strippedCmdDef);
                                countSql = strippedCountSql;
                                countedWithoutOrderBy = true;
                            }
                            catch (SqlException strippedEx) when (strippedEx.Number == 1033)
                            {
                            }
                        }

                        if (!countedWithoutOrderBy)
                        {
                            // Fallback for queries where ORDER BY cannot be stripped cleanly (e.g., TOP/OFFSET in inner query)
                            string offsetFinalSql = ApplyFilter(sql, filter, true);
                            string offsetSql = $"SELECT COUNT(*) FROM ({offsetFinalSql}) AS _CountQ";
                            var offsetCmdDef = new CommandDefinition(offsetSql, parameters, commandTimeout: timeout, cancellationToken: cancellationToken);
                            count = await conn.ExecuteScalarAsync<int>(offsetCmdDef);
                            countSql = offsetSql;
                        }
                    }

                    string paramLog = GetParamString(parameters);
                    _logger.LogInfo("Query Executed. SQL: {Sql} | Params: {Params} | Results: {Count}", countSql, paramLog, count);

                    return count;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "GetQueryCountAsync: Error: {ErrorMessage}", ex.Message);
                throw;
            }
        }

        public async Task<IReadOnlyList<object?[]>> GetQueryPageAsync(string server, string database, string? user, string? pass, string sql, object? parameters, int offset, int limit, string? sortCol, string? sortDir, string? filter = null, CancellationToken cancellationToken = default)
        {
            int timeout = GetQueryCommandTimeout();
            string finalSql = ApplyFilter(sql, filter);

            string orderBy = "(SELECT NULL)";
            if (!string.IsNullOrEmpty(sortCol))
            {
                string safeCol = sortCol.Replace("[", "").Replace("]", "");
                if (safeCol.Equals("Field", StringComparison.OrdinalIgnoreCase))
                {
                    orderBy = $"TRY_CAST(SUBSTRING([{safeCol}], 2, LEN([{safeCol}])) AS INT) {sortDir}, [{safeCol}] {sortDir}";
                }
                else
                {
                    orderBy = $"[{safeCol}] {sortDir}";
                }
            }

            string pageSql = $@"
                SELECT * FROM ({finalSql}) AS _PageQ
                ORDER BY {orderBy}
                OFFSET {offset} ROWS FETCH NEXT {limit} ROWS ONLY";

            using (var conn = new SqlConnection(GetConnectionString(server, database, user, pass)))
            {
                await conn.OpenAsync(cancellationToken);
                var cmdDef = new CommandDefinition(pageSql, parameters, commandTimeout: timeout, cancellationToken: cancellationToken);
                DbDataReader reader;
                try
                {
                    reader = await conn.ExecuteReaderAsync(cmdDef);
                }
                catch (SqlException ex) when (ex.Number == 1033)
                {
                    if (string.IsNullOrEmpty(sortCol) &&
                        string.IsNullOrWhiteSpace(filter) &&
                        !HasTopLevelOffsetFetch(sql))
                    {
                        string trimmedUserSql = TrimTrailingSemicolon(sql);
                        string directPageSql = $"{trimmedUserSql}\nOFFSET {offset} ROWS FETCH NEXT {limit} ROWS ONLY";
                        var directCmdDef = new CommandDefinition(directPageSql, parameters, commandTimeout: timeout, cancellationToken: cancellationToken);
                        reader = await conn.ExecuteReaderAsync(directCmdDef);
                    }
                    else
                    {
                        string offsetFinalSql = ApplyFilter(sql, filter, true);
                        string offsetPageSql = $@"
                            SELECT * FROM ({offsetFinalSql}) AS _PageQ
                            ORDER BY {orderBy}
                            OFFSET {offset} ROWS FETCH NEXT {limit} ROWS ONLY";
                        var offsetCmdDef = new CommandDefinition(offsetPageSql, parameters, commandTimeout: timeout, cancellationToken: cancellationToken);
                        reader = await conn.ExecuteReaderAsync(offsetCmdDef);
                    }
                }

                using (reader)
                {
                    var rows = new List<object?[]>(Math.Min(limit, 1024));
                    int fieldCount = reader.FieldCount;
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        var values = new object[fieldCount];
                        reader.GetValues(values);
                        rows.Add(values);
                    }
                    return rows;
                }
            }
        }

        public async Task<DataTable> GetQuerySchemaAsync(string server, string database, string? user, string? pass, string sql, object? parameters, CancellationToken cancellationToken = default)
        {
            int timeout = GetQueryCommandTimeout();
            string schemaSql = $"SELECT TOP 0 * FROM ({sql}) AS _SchemaQ";

            LogQuery("GetQuerySchemaAsync", schemaSql, parameters);

            using (var conn = new SqlConnection(GetConnectionString(server, database, user, pass)))
            {
                await conn.OpenAsync(cancellationToken);
                var cmdDef = new CommandDefinition(schemaSql, parameters, commandTimeout: timeout, cancellationToken: cancellationToken);

                DbDataReader reader;
                try
                {
                    reader = await conn.ExecuteReaderAsync(cmdDef);
                }
                catch (SqlException ex) when (ex.Number == 1033)
                {
                    string strippedSql = TryStripTrailingOrderBy(sql, out string s) ? s : $"{sql} OFFSET 0 ROWS";
                    string offsetSchemaSql = $"SELECT TOP 0 * FROM ({strippedSql}) AS _SchemaQ";
                    var offsetCmdDef = new CommandDefinition(offsetSchemaSql, parameters, commandTimeout: timeout, cancellationToken: cancellationToken);
                    reader = await conn.ExecuteReaderAsync(offsetCmdDef);
                }

                using (reader)
                {
                    var typeMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        typeMap[reader.GetName(i)] = reader.GetDataTypeName(i);
                    }

                    var dt = new DataTable();
                    dt.Load(reader);

                    foreach (DataColumn col in dt.Columns)
                    {
                        if (typeMap.TryGetValue(col.ColumnName, out string? sqlType))
                        {
                            col.ExtendedProperties["SqlType"] = sqlType;
                        }
                    }

                    _logger.LogDebug("GetQuerySchemaAsync: Returned {ColumnCount} columns", dt.Columns.Count);
                    return dt;
                }
            }
        }

        private void LogQuery(string method, string sql, object? parameters)
        {
            string paramLog = GetParamString(parameters);
            _logger.LogDebug("{Method}: Executing SQL: {Sql} | Params: {Params}", method, sql, paramLog);
        }

        private string GetParamString(object? parameters)
        {
            if (parameters is DynamicParameters dp)
            {
                var list = new List<string>();
                foreach (var name in dp.ParameterNames)
                {
                    var val = dp.Get<object>(name);
                    list.Add($"{name}={val}");
                }
                return string.Join(", ", list);
            }
            return "";
        }

        public async Task<DbDataReader> GetQueryDataReaderAsync(string server, string database, string? user, string? pass, string sql, object? parameters, CancellationToken cancellationToken = default)
        {
            var conn = new SqlConnection(GetConnectionString(server, database, user, pass));
            await conn.OpenAsync(cancellationToken);

            var cmd = new SqlCommand(sql, conn) { CommandTimeout = GetQueryCommandTimeout() };
            try
            {
                if (parameters is DynamicParameters dp)
                {
                    foreach (var name in dp.ParameterNames)
                    {
                        var val = dp.Get<object>(name);
                        cmd.Parameters.AddWithValue(name, val ?? DBNull.Value);
                    }
                }

                return await cmd.ExecuteReaderAsync(CommandBehavior.CloseConnection, cancellationToken);
            }
            catch
            {
                cmd.Dispose();
                conn.Dispose();
                throw;
            }
        }

        private string ApplyFilter(string sql, string? filter, bool useOffset = false)
        {
            string innerSql = sql;
            if (useOffset)
            {
                innerSql = $"{TrimTrailingSemicolon(sql)} OFFSET 0 ROWS";
            }
            if (string.IsNullOrWhiteSpace(filter)) return innerSql;
            return $"SELECT * FROM ({innerSql}) AS _FilterQ WHERE {filter}";
        }

        internal static string TrimTrailingSemicolon(string sql)
        {
            if (string.IsNullOrEmpty(sql)) return sql;
            return sql.TrimEnd().TrimEnd(';').TrimEnd();
        }

        internal static bool HasTopLevelOffsetFetch(string sql)
        {
            if (string.IsNullOrWhiteSpace(sql)) return false;

            var tokens = ExtractTopLevelKeywords(sql);
            int lastOrderByIdx = FindLastTopLevelOrderByIndex(tokens);
            if (lastOrderByIdx < 0) return false;

            for (int i = lastOrderByIdx + 2; i < tokens.Count; i++)
            {
                if (tokens[i].Word == "OFFSET")
                {
                    return true;
                }
            }
            return false;
        }

        internal static bool TryStripTrailingOrderBy(string sql, out string strippedSql)
        {
            strippedSql = sql;
            if (string.IsNullOrWhiteSpace(sql)) return false;

            string trimmed = TrimTrailingSemicolon(sql);
            var tokens = ExtractTopLevelKeywords(trimmed);
            if (tokens.Count < 2) return false;

            // Never strip ORDER BY if the outer query has a top-level TOP or OFFSET/FETCH
            foreach (var tok in tokens)
            {
                if (tok.Word == "TOP" || tok.Word == "OFFSET")
                {
                    return false;
                }
            }

            int lastOrderByIdx = FindLastTopLevelOrderByIndex(tokens);
            if (lastOrderByIdx < 0) return false;

            // Ensure no trailing top-level set operators, FOR XML/JSON, or OPTION hints after ORDER BY
            for (int i = lastOrderByIdx + 2; i < tokens.Count; i++)
            {
                string w = tokens[i].Word;
                if (w == "UNION" || w == "EXCEPT" || w == "INTERSECT" || w == "FOR" || w == "OPTION")
                {
                    return false;
                }
            }

            int cutIndex = tokens[lastOrderByIdx].StartIndex;
            if (cutIndex <= 0) return false;

            strippedSql = trimmed.Substring(0, cutIndex).TrimEnd();
            return !string.IsNullOrWhiteSpace(strippedSql);
        }

        private static int FindLastTopLevelOrderByIndex(List<(string Word, int StartIndex)> tokens)
        {
            for (int i = tokens.Count - 2; i >= 0; i--)
            {
                if (tokens[i].Word == "ORDER" && tokens[i + 1].Word == "BY")
                {
                    return i;
                }
            }
            return -1;
        }

        private static List<(string Word, int StartIndex)> ExtractTopLevelKeywords(string sql)
        {
            var tokens = new List<(string Word, int StartIndex)>();
            bool inString = false;
            bool inBracket = false;
            bool inQuoteIdent = false;
            bool inLineComment = false;
            bool inBlockComment = false;
            int parenDepth = 0;

            int i = 0;
            while (i < sql.Length)
            {
                char c = sql[i];
                char next = i + 1 < sql.Length ? sql[i + 1] : '\0';

                if (inLineComment)
                {
                    if (c == '\n') inLineComment = false;
                    i++;
                    continue;
                }

                if (inBlockComment)
                {
                    if (c == '*' && next == '/')
                    {
                        inBlockComment = false;
                        i += 2;
                    }
                    else
                    {
                        i++;
                    }
                    continue;
                }

                if (inString)
                {
                    if (c == '\'')
                    {
                        if (next == '\'') { i += 2; continue; }
                        inString = false;
                    }
                    i++;
                    continue;
                }

                if (inBracket)
                {
                    if (c == ']')
                    {
                        if (next == ']') { i += 2; continue; }
                        inBracket = false;
                    }
                    i++;
                    continue;
                }

                if (inQuoteIdent)
                {
                    if (c == '"')
                    {
                        if (next == '"') { i += 2; continue; }
                        inQuoteIdent = false;
                    }
                    i++;
                    continue;
                }

                if (c == '\'') { inString = true; i++; continue; }
                if (c == '[') { inBracket = true; i++; continue; }
                if (c == '"') { inQuoteIdent = true; i++; continue; }
                if (c == '-' && next == '-') { inLineComment = true; i += 2; continue; }
                if (c == '/' && next == '*') { inBlockComment = true; i += 2; continue; }

                if (c == '(') { parenDepth++; i++; continue; }
                if (c == ')') { if (parenDepth > 0) parenDepth--; i++; continue; }

                if (char.IsLetter(c) || c == '_')
                {
                    int start = i;
                    while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
                    {
                        i++;
                    }
                    if (parenDepth == 0)
                    {
                        tokens.Add((sql.Substring(start, i - start).ToUpperInvariant(), start));
                    }
                    continue;
                }

                i++;
            }

            return tokens;
        }

        public IEnumerable<string> GetLocalServers()
        {
            var servers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddLocalRegistryInstances(servers);
            return servers.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public async Task<IEnumerable<string>> GetServersAsync(CancellationToken cancellationToken = default)
        {
            return await Task.Run(() =>
            {
                var servers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // 1. Instant local SQL Server instances from Windows Registry
                AddLocalRegistryInstances(servers);

                // 2. Network/Browser SQL Server discovery
                try
                {
                    var instance = Microsoft.Data.Sql.SqlDataSourceEnumerator.Instance;
                    var table = instance.GetDataSources();
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (System.Data.DataRow row in table.Rows)
                    {
                        string serverName = row["ServerName"]?.ToString()?.Trim() ?? "";
                        string instanceName = row["InstanceName"]?.ToString()?.Trim() ?? "";
                        if (string.IsNullOrEmpty(serverName)) continue;

                        servers.Add(string.IsNullOrEmpty(instanceName)
                            ? serverName
                            : $"{serverName}\\{instanceName}");
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError("Error discovering SQL Servers", ex);
                }

                return servers.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
            }, cancellationToken);
        }

        private static void AddLocalRegistryInstances(HashSet<string> servers)
        {
            const string regPath = @"SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL";
            string machine = Environment.MachineName;

            foreach (var view in new[] { Microsoft.Win32.RegistryView.Registry64, Microsoft.Win32.RegistryView.Registry32 })
            {
                try
                {
                    using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, view);
                    using var instanceKey = baseKey.OpenSubKey(regPath);
                    if (instanceKey == null) continue;

                    foreach (string name in instanceKey.GetValueNames())
                    {
                        if (string.Equals(name, "MSSQLSERVER", StringComparison.OrdinalIgnoreCase))
                        {
                            servers.Add(machine);
                        }
                        else if (!string.IsNullOrWhiteSpace(name))
                        {
                            servers.Add($"{machine}\\{name}");
                        }
                    }
                }
                catch
                {
                    // Ignore registry access issues
                }
            }
        }

        public async Task<IEnumerable<string>> GetDatabasesAsync(string server, string? user, string? pass, CancellationToken cancellationToken = default)
        {
            using (var conn = new SqlConnection(GetConnectionString(server, "master", user, pass)))
            {
                await conn.OpenAsync(cancellationToken);
                var cmdDef = new CommandDefinition("SELECT name FROM sys.databases ORDER BY name", cancellationToken: cancellationToken);
                return await conn.QueryAsync<string>(cmdDef);
            }
        }

        public async Task<IEnumerable<string>> GetTablesAsync(string server, string database, string? user, string? pass, CancellationToken cancellationToken = default)
        {
            using (var conn = new SqlConnection(GetConnectionString(server, database, user, pass)))
            {
                await conn.OpenAsync(cancellationToken);
                var cmdDef = new CommandDefinition("SELECT NAME FROM sys.tables ORDER BY NAME", cancellationToken: cancellationToken);
                return await conn.QueryAsync<string>(cmdDef);
            }
        }

        public async Task<bool> TableExistsAsync(string server, string database, string? user, string? pass, string tableName, CancellationToken cancellationToken = default)
        {
            using (var conn = new SqlConnection(GetConnectionString(server, database, user, pass)))
            {
                await conn.OpenAsync(cancellationToken);
                string sql = "SELECT COUNT(*) FROM sys.tables WHERE name = @Name";
                var cmdDef = new CommandDefinition(sql, new { Name = tableName }, cancellationToken: cancellationToken);
                return await conn.ExecuteScalarAsync<int>(cmdDef) > 0;
            }
        }

        public async Task<List<string>> GetColumnDescriptionsAsync(string server, string database, string? user, string? pass, IEnumerable<string> columnNames, CancellationToken cancellationToken = default)
        {
             using (var conn = new SqlConnection(GetConnectionString(server, database, user, pass)))
             {
                 await conn.OpenAsync(cancellationToken);
                 var hasRbFields = await conn.ExecuteScalarAsync<int>(
                     new CommandDefinition("SELECT CASE WHEN OBJECT_ID('dbo.RB_FIELDS', 'U') IS NOT NULL THEN 1 ELSE 0 END", cancellationToken: cancellationToken)) == 1;
                 if (!hasRbFields)
                 {
                     return columnNames.Select(_ => "").ToList();
                 }

                 string sql = "SELECT F1453 as Name, F1454 as Description FROM RB_FIELDS WHERE F1453 IN @Names";
                 var cmdDef = new CommandDefinition(sql, new { Names = columnNames }, cancellationToken: cancellationToken);
                 var result = await conn.QueryAsync(cmdDef);

                 var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                 foreach(var r in result)
                 {
                     string? name = r.Name?.ToString()?.Trim();
                     if (!string.IsNullOrEmpty(name))
                     {
                         dict[name] = r.Description?.ToString()?.Trim() ?? "";
                     }
                 }

                 var list = new List<string>();
                 foreach(var name in columnNames)
                 {
                     if (dict.TryGetValue(name, out string? desc))
                         list.Add(desc ?? "");
                     else
                         list.Add("");
                 }
                 return list;
             }
        }

        public async Task<Dictionary<string, List<string>>> GetDatabaseSchemaAsync(string server, string database, string? user, string? pass, CancellationToken cancellationToken = default)
        {
            using (var conn = new SqlConnection(GetConnectionString(server, database, user, pass)))
            {
                await conn.OpenAsync(cancellationToken);
                string sql = @"
                    SELECT t.name as TableName, c.name as ColumnName
                    FROM sys.tables t
                    INNER JOIN sys.columns c ON t.object_id = c.object_id
                    ORDER BY t.name, c.name";

                var cmdDef = new CommandDefinition(sql, cancellationToken: cancellationToken);
                var rows = await conn.QueryAsync(cmdDef);

                var schema = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in rows)
                {
                    string tableName = row.TableName;
                    string columnName = row.ColumnName;

                    if (!schema.TryGetValue(tableName, out var columns))
                    {
                        columns = new List<string>();
                        schema[tableName] = columns;
                    }
                    columns.Add(columnName);
                }
                return schema;
            }
        }

        public async Task<long> GetTotalMatchCountAsync(string server, string database, string? user, string? pass, string sql, object? parameters, string? filterClause, string? filterText, Dictionary<string, string?> columnTypes, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(filterText)) return 0;
            string safeFilter = filterText.Replace("'", "''");

            List<string> whereParts = new List<string>();
            foreach (var kvp in columnTypes)
            {
                string col = kvp.Key;
                string? type = kvp.Value;
                if (type != null && SafeStringTypes.Contains(type))
                {
                    whereParts.Add($"[{col}] LIKE '%{safeFilter}%'");
                }
                else
                {
                    whereParts.Add($"CAST([{col}] AS NVARCHAR(MAX)) LIKE '%{safeFilter}%'");
                }
            }
            string whereExpression = string.Join(" OR ", whereParts);

            string finalSql = ApplyFilter(sql, filterClause);
            string countSql = $"SELECT COUNT(*) FROM ({finalSql}) AS _CountQ WHERE ({whereExpression})";

            int timeout = GetQueryCommandTimeout();
            using (var conn = new SqlConnection(GetConnectionString(server, database, user, pass)))
            {
                await conn.OpenAsync(cancellationToken);
                var cmdDef = new CommandDefinition(countSql, parameters, commandTimeout: timeout, cancellationToken: cancellationToken);
                object? result;
                try
                {
                    result = await conn.ExecuteScalarAsync<object>(cmdDef);
                }
                catch (SqlException ex) when (ex.Number == 1033)
                {
                    string offsetFinalSql = ApplyFilter(sql, filterClause, true);
                    string offsetSql = $"SELECT COUNT(*) FROM ({offsetFinalSql}) AS _CountQ WHERE ({whereExpression})";
                    var offsetCmdDef = new CommandDefinition(offsetSql, parameters, commandTimeout: timeout, cancellationToken: cancellationToken);
                    result = await conn.ExecuteScalarAsync<object>(offsetCmdDef);
                }

                if (result == null || result == DBNull.Value) return 0;
                return Convert.ToInt64(result);
            }
        }

        public async Task<long> GetTotalMatchedCellsCountAsync(string server, string database, string? user, string? pass, string sql, object? parameters, string? filterClause, string? filterText, Dictionary<string, string?> columnTypes, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(filterText)) return 0;
            string safeFilter = filterText.Replace("'", "''");

            List<string> whereParts = new List<string>();
            List<string> sumParts = new List<string>();

            foreach (var kvp in columnTypes)
            {
                string col = kvp.Key;
                string? type = kvp.Value;
                string condition;

                if (type != null && SafeStringTypes.Contains(type))
                {
                    condition = $"[{col}] LIKE '%{safeFilter}%'";
                }
                else
                {
                    condition = $"CAST([{col}] AS NVARCHAR(MAX)) LIKE '%{safeFilter}%'";
                }

                whereParts.Add(condition);
                sumParts.Add($"(CASE WHEN {condition} THEN 1 ELSE 0 END)");
            }
            string whereExpression = string.Join(" OR ", whereParts);
            string sumExpression = string.Join(" + ", sumParts);

            string finalSql = ApplyFilter(sql, filterClause);
            string countSql = $"SELECT SUM({sumExpression}) FROM ({finalSql}) AS _CountQ WHERE ({whereExpression})";

            int timeout = GetQueryCommandTimeout();
            using (var conn = new SqlConnection(GetConnectionString(server, database, user, pass)))
            {
                await conn.OpenAsync(cancellationToken);
                var cmdDef = new CommandDefinition(countSql, parameters, commandTimeout: timeout, cancellationToken: cancellationToken);
                object? result;
                try
                {
                    result = await conn.ExecuteScalarAsync<object>(cmdDef);
                }
                catch (SqlException ex) when (ex.Number == 1033)
                {
                    string offsetFinalSql = ApplyFilter(sql, filterClause, true);
                    string offsetSql = $"SELECT SUM({sumExpression}) FROM ({offsetFinalSql}) AS _CountQ WHERE ({whereExpression})";
                    var offsetCmdDef = new CommandDefinition(offsetSql, parameters, commandTimeout: timeout, cancellationToken: cancellationToken);
                    result = await conn.ExecuteScalarAsync<object>(offsetCmdDef);
                }

                if (result == null || result == DBNull.Value) return 0;
                return Convert.ToInt64(result);
            }
        }

        public async Task<long> GetPrecedingMatchedCellsCountAsync(string server, string database, string? user, string? pass, string sql, object? parameters, string? filterClause, string? filterText, Dictionary<string, string?> columnTypes, int limitRowIndex, string? sortCol, string? sortDir, CancellationToken cancellationToken = default)
        {
            if (limitRowIndex <= 0) return 0;
            if (string.IsNullOrWhiteSpace(filterText)) return 0;
            string safeFilter = filterText.Replace("'", "''");

            List<string> whereParts = new List<string>();
            List<string> sumParts = new List<string>();

            foreach (var kvp in columnTypes)
            {
                string col = kvp.Key;
                string? type = kvp.Value;
                string condition;

                if (type != null && SafeStringTypes.Contains(type))
                {
                    condition = $"[{col}] LIKE '%{safeFilter}%'";
                }
                else
                {
                    condition = $"CAST([{col}] AS NVARCHAR(MAX)) LIKE '%{safeFilter}%'";
                }

                whereParts.Add(condition);
                sumParts.Add($"(CASE WHEN {condition} THEN 1 ELSE 0 END)");
            }
            string whereExpression = string.Join(" OR ", whereParts);
            string sumExpression = string.Join(" + ", sumParts);

            string finalSql = ApplyFilter(sql, filterClause);

            string orderBy = "(SELECT NULL)";
            if (!string.IsNullOrEmpty(sortCol))
            {
                string safeCol = sortCol.Replace("[", "").Replace("]", "");
                if (safeCol.Equals("Field", StringComparison.OrdinalIgnoreCase))
                {
                    orderBy = $"TRY_CAST(SUBSTRING([{safeCol}], 2, LEN([{safeCol}])) AS INT) {sortDir}, [{safeCol}] {sortDir}";
                }
                else
                {
                    orderBy = $"[{safeCol}] {sortDir}";
                }
            }

            string countSql = $@"
                SELECT SUM({sumExpression})
                FROM (
                    SELECT * FROM ({finalSql}) AS _Base
                    ORDER BY {orderBy}
                    OFFSET 0 ROWS FETCH NEXT {limitRowIndex} ROWS ONLY
                ) AS _Preceding
                WHERE ({whereExpression})";

            int timeout = GetQueryCommandTimeout();
            using (var conn = new SqlConnection(GetConnectionString(server, database, user, pass)))
            {
                await conn.OpenAsync(cancellationToken);
                var cmdDef = new CommandDefinition(countSql, parameters, commandTimeout: timeout, cancellationToken: cancellationToken);
                object? result;
                try
                {
                    result = await conn.ExecuteScalarAsync<object>(cmdDef);
                }
                catch (SqlException ex) when (ex.Number == 1033)
                {
                    string offsetFinalSql = ApplyFilter(sql, filterClause, true);
                    string offsetSql = $@"
                        SELECT SUM({sumExpression})
                        FROM (
                            SELECT * FROM ({offsetFinalSql}) AS _Base
                            ORDER BY {orderBy}
                            OFFSET 0 ROWS FETCH NEXT {limitRowIndex} ROWS ONLY
                        ) AS _Preceding
                        WHERE ({whereExpression})";
                    var offsetCmdDef = new CommandDefinition(offsetSql, parameters, commandTimeout: timeout, cancellationToken: cancellationToken);
                    result = await conn.ExecuteScalarAsync<object>(offsetCmdDef);
                }

                if (result == null || result == DBNull.Value) return 0;
                return Convert.ToInt64(result);
            }
        }

        public async Task<long> GetPrecedingMatchCountAsync(string server, string database, string? user, string? pass, string sql, object? parameters, string? filterClause, string? filterText, Dictionary<string, string?> columnTypes, int limitRowIndex, string? sortCol, string? sortDir, CancellationToken cancellationToken = default)
        {
            if (limitRowIndex <= 0) return 0;
            if (string.IsNullOrWhiteSpace(filterText)) return 0;
            string safeFilter = filterText.Replace("'", "''");

            List<string> whereParts = new List<string>();
            foreach (var kvp in columnTypes)
            {
                string col = kvp.Key;
                string? type = kvp.Value;
                if (type != null && SafeStringTypes.Contains(type))
                {
                    whereParts.Add($"[{col}] LIKE '%{safeFilter}%'");
                }
                else
                {
                    whereParts.Add($"CAST([{col}] AS NVARCHAR(MAX)) LIKE '%{safeFilter}%'");
                }
            }
            string whereExpression = string.Join(" OR ", whereParts);

            string finalSql = ApplyFilter(sql, filterClause);

            string orderBy = "(SELECT NULL)";
            if (!string.IsNullOrEmpty(sortCol))
            {
                string safeCol = sortCol.Replace("[", "").Replace("]", "");
                if (safeCol.Equals("Field", StringComparison.OrdinalIgnoreCase))
                {
                    orderBy = $"TRY_CAST(SUBSTRING([{safeCol}], 2, LEN([{safeCol}])) AS INT) {sortDir}, [{safeCol}] {sortDir}";
                }
                else
                {
                    orderBy = $"[{safeCol}] {sortDir}";
                }
            }

            string countSql = $@"
                SELECT COUNT(*)
                FROM (
                    SELECT * FROM ({finalSql}) AS _Base
                    ORDER BY {orderBy}
                    OFFSET 0 ROWS FETCH NEXT {limitRowIndex} ROWS ONLY
                ) AS _Preceding
                WHERE ({whereExpression})";

            int timeout = GetQueryCommandTimeout();
            using (var conn = new SqlConnection(GetConnectionString(server, database, user, pass)))
            {
                await conn.OpenAsync(cancellationToken);
                var cmdDef = new CommandDefinition(countSql, parameters, commandTimeout: timeout, cancellationToken: cancellationToken);
                object? result;
                try
                {
                    result = await conn.ExecuteScalarAsync<object>(cmdDef);
                }
                catch (SqlException ex) when (ex.Number == 1033)
                {
                    string offsetFinalSql = ApplyFilter(sql, filterClause, true);
                    string offsetSql = $@"
                        SELECT COUNT(*)
                        FROM (
                            SELECT * FROM ({offsetFinalSql}) AS _Base
                            ORDER BY {orderBy}
                            OFFSET 0 ROWS FETCH NEXT {limitRowIndex} ROWS ONLY
                        ) AS _Preceding
                        WHERE ({whereExpression})";
                    var offsetCmdDef = new CommandDefinition(offsetSql, parameters, commandTimeout: timeout, cancellationToken: cancellationToken);
                    result = await conn.ExecuteScalarAsync<object>(offsetCmdDef);
                }

                if (result == null || result == DBNull.Value) return 0;
                return Convert.ToInt64(result);
            }
        }

        public async Task<List<string>> GetAllMatchesAsync(string server, string database, string? user, string? pass, string sql, object? parameters, string? filterClause, string searchText, Dictionary<string, string?> columnTypes, CancellationToken cancellationToken = default)
        {
            var results = new List<string>();
            if (string.IsNullOrWhiteSpace(searchText)) return results;

            string finalSql = ApplyFilter(sql, filterClause);

            using (var conn = new SqlConnection(GetConnectionString(server, database, user, pass)))
            {
                await conn.OpenAsync(cancellationToken);
                var cmd = new SqlCommand(finalSql, conn) { CommandTimeout = GetQueryCommandTimeout() };
                if (parameters is DynamicParameters dp)
                {
                    foreach (var name in dp.ParameterNames)
                    {
                        var val = dp.Get<object>(name);
                        cmd.Parameters.AddWithValue(name, val ?? DBNull.Value);
                    }
                }

                try
                {
                    using (var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken))
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            for (int i = 0; i < reader.FieldCount; i++)
                            {
                                string colName = reader.GetName(i);
                                if (!columnTypes.ContainsKey(colName)) continue;

                                var val = reader.GetValue(i);
                                if (val != DBNull.Value)
                                {
                                    string sVal = val.ToString() ?? "";
                                    if (sVal.IndexOf(searchText, StringComparison.OrdinalIgnoreCase) >= 0)
                                    {
                                        results.Add(sVal);
                                    }
                                }
                            }
                        }
                    }
                }
                catch (SqlException ex) when (ex.Number == 1033)
                {
                    string offsetFinalSql = ApplyFilter(sql, filterClause, true);
                    cmd.CommandText = $"SELECT * FROM ({offsetFinalSql}) AS _Base";
                    using (var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken))
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            for (int i = 0; i < reader.FieldCount; i++)
                            {
                                string colName = reader.GetName(i);
                                if (!columnTypes.ContainsKey(colName)) continue;

                                var val = reader.GetValue(i);
                                if (val != DBNull.Value)
                                {
                                    string sVal = val.ToString() ?? "";
                                    if (sVal.IndexOf(searchText, StringComparison.OrdinalIgnoreCase) >= 0)
                                    {
                                        results.Add(sVal);
                                    }
                                }
                            }
                        }
                    }
                }
            }

            return results;
        }

        public async Task<string?> GetDatabaseTemplateAsync(string server, string database, string? user, string? pass, CancellationToken cancellationToken = default)
        {
            try
            {
                string sql = "SELECT CAST(value AS NVARCHAR(MAX)) FROM sys.extended_properties WHERE name = 'OriginalTemplateDB'";
                using (var conn = new SqlConnection(GetConnectionString(server, database, user, pass)))
                {
                    await conn.OpenAsync(cancellationToken);
                    return await conn.ExecuteScalarAsync<string>(new CommandDefinition(sql, cancellationToken: cancellationToken));
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "GetDatabaseTemplateAsync failed for db {Database}", database);
                return null;
            }
        }

        public async Task DropDatabaseAsync(string server, string database, string? user, string? pass, CancellationToken cancellationToken = default)
        {
            string safeDb = database.Replace("]", "]]");
            string sql = $@"
                ALTER DATABASE [{safeDb}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{safeDb}];
            ";
            using (var conn = new SqlConnection(GetConnectionString(server, "master", user, pass)))
            {
                await conn.OpenAsync(cancellationToken);
                await conn.ExecuteAsync(new CommandDefinition(sql, cancellationToken: cancellationToken));
            }
        }

        public async Task PerformImportProcessAsync(
            string server,
            string? user,
            string? pass,
            string targetDatabase,
            string? templateDatabase,
            List<string> sqlFiles,
            Action<ViewModels.ImportProgressInfo> progressCallback,
            Func<string, Task<Services.ExistingTableAction>> tableExistsPromptCallback,
            Func<string, List<Models.MissingColumnInfo>, bool, Task<Models.MissingColumnDialogResult>> missingColumnsPromptCallback,
            bool confirmInferredTypes = false,
            FieldsCsvImportOptions? fieldsCsvOptions = null,
            CustomRbSqlImportOptions? customRbSqlOptions = null,
            CancellationToken cancellationToken = default)
        {
            await Task.Run(async () =>
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // Sanitize database names to prevent SQL injection in DDL statements
                    string safeTargetDb = targetDatabase.Replace("]", "]]");
                    bool hasTemplateDb = !string.IsNullOrWhiteSpace(templateDatabase);
                    string? safeTemplateDb = hasTemplateDb ? templateDatabase!.Replace("]", "]]") : null;
                    string schemaSourceLabel = hasTemplateDb
                        ? $"TemplateDatabase ({templateDatabase})"
                        : (fieldsCsvOptions != null
                            ? "Fields.csv"
                            : (customRbSqlOptions != null ? "CustomRB_SQL" : "InferFromSql"));

                    var importStopwatch = Stopwatch.StartNew();
                    long totalRowsImported = 0;

                    progressCallback(new ViewModels.ImportProgressInfo { IsIndeterminate = true, Message = "Connecting to server..." });

                    // 1. Check if Target DB exists
                    bool dbExists = false;
                    using (var connMaster = new SqlConnection(GetConnectionString(server, "master", user, pass)))
                    {
                        await connMaster.OpenAsync(cancellationToken).ConfigureAwait(false);
                        dbExists = await connMaster.ExecuteScalarAsync<int>(
                            new CommandDefinition("SELECT COUNT(*) FROM sys.databases WHERE name = @name", new { name = targetDatabase }, cancellationToken: cancellationToken))
                            .ConfigureAwait(false) > 0;

                        if (!dbExists)
                        {
                            progressCallback(new ViewModels.ImportProgressInfo { IsIndeterminate = true, Message = $"Creating database '{targetDatabase}'..." });
                            // Cannot parameterize CREATE DATABASE
                            await connMaster.ExecuteAsync(new CommandDefinition($"CREATE DATABASE [{safeTargetDb}]", cancellationToken: cancellationToken)).ConfigureAwait(false);
                            _logger.LogInfo("Created target database {TargetDatabase}", targetDatabase);
                        }
                    }

                    if (!dbExists && hasTemplateDb)
                    {
                        // Add extended property for OriginalTemplateDB
                        using (var connTarget = new SqlConnection(GetConnectionString(server, targetDatabase, user, pass)))
                        {
                            await connTarget.OpenAsync(cancellationToken).ConfigureAwait(false);
                            string addPropSql = @"
                                EXEC sys.sp_addextendedproperty
                                    @name = N'OriginalTemplateDB',
                                    @value = @TemplateDbName;";
                            await connTarget.ExecuteAsync(new CommandDefinition(addPropSql, new { TemplateDbName = templateDatabase }, cancellationToken: cancellationToken)).ConfigureAwait(false);
                        }
                    }

                    // 2. Base tables to copy from Template DB to Target DB (only when a template DB is provided)
                    string[] baseTables = hasTemplateDb ? new[] { "RB_FIELDS", "RB_TABLES" } : Array.Empty<string>();
                    bool populateFromFieldsCsv = !hasTemplateDb && fieldsCsvOptions != null && fieldsCsvOptions.PopulateMetadataTables;

                    // Queue custom RB_FIELDS.sql / RB_TABLES.sql before regular data scripts and avoid double-executing duplicates
                    var allFilesToProcess = new List<ImportFileWorkItem>();
                    var seenFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    if (!hasTemplateDb && customRbSqlOptions != null)
                    {
                        if (!string.IsNullOrWhiteSpace(customRbSqlOptions.RbFieldsSqlPath))
                        {
                            string fullPath = NormalizeImportFilePath(customRbSqlOptions.RbFieldsSqlPath);
                            if (seenFilePaths.Add(fullPath))
                            {
                                allFilesToProcess.Add(new ImportFileWorkItem(customRbSqlOptions.RbFieldsSqlPath, "RB_FIELDS", IsMetadataSql: true));
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(customRbSqlOptions.RbTablesSqlPath))
                        {
                            string fullPath = NormalizeImportFilePath(customRbSqlOptions.RbTablesSqlPath);
                            if (seenFilePaths.Add(fullPath))
                            {
                                allFilesToProcess.Add(new ImportFileWorkItem(customRbSqlOptions.RbTablesSqlPath, "RB_TABLES", IsMetadataSql: true));
                            }
                        }
                    }

                    long totalInputBytes = 0;
                    foreach (var file in sqlFiles)
                    {
                        string fullPath = NormalizeImportFilePath(file);
                        if (seenFilePaths.Add(fullPath))
                        {
                            allFilesToProcess.Add(new ImportFileWorkItem(file, DefaultTableName: null, IsMetadataSql: false));
                        }
                    }

                    foreach (var item in allFilesToProcess)
                    {
                        try
                        {
                            totalInputBytes += new FileInfo(item.FilePath).Length;
                        }
                        catch { }
                    }

                    _logger.LogInfo(
                        "Import session initialized: TargetDb={TargetDb}, DbExisted={DbExisted}, SchemaSource={SchemaSource}, QueuedFiles={FileCount}, TotalSizeKB={TotalSizeKB:N0}",
                        targetDatabase, dbExists, schemaSourceLabel, allFilesToProcess.Count, totalInputBytes / 1024);

                    int totalSteps = baseTables.Length + (populateFromFieldsCsv ? 1 : 0) + allFilesToProcess.Count;
                    if (totalSteps == 0) totalSteps = 1;
                    int currentStep = 0;

                    if (populateFromFieldsCsv && fieldsCsvOptions != null)
                    {
                        progressCallback(new ViewModels.ImportProgressInfo
                        {
                            IsIndeterminate = true,
                            Percentage = 0,
                            Message = "Populating RB_FIELDS & RB_TABLES from Fields.csv..."
                        });
                        _logger.LogInfo("Populating RB_FIELDS & RB_TABLES from Fields.csv ({FieldCount} dictionary entries)", fieldsCsvOptions.Entries.Count);
                        await PopulateMetadataTablesFromDictionaryAsync(server, targetDatabase, user, pass, fieldsCsvOptions.Entries, cancellationToken).ConfigureAwait(false);
                        currentStep++;
                    }

                    foreach (var table in baseTables)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        progressCallback(new ViewModels.ImportProgressInfo
                        {
                            IsIndeterminate = false,
                            Percentage = ((double)currentStep / totalSteps) * 100,
                            Message = $"Copying base schema: {table}"
                        });

                        // We need to copy these into the target database.
                        // For standard tables we can use SELECT * INTO
                        string targetTableName = table.Contains(".") ? table.Split('.')[1] : table;
                        string sourceTableName = table.Contains(".") ? table : $"[dbo].[{table}]";

                        using (var targetConn = new SqlConnection(GetConnectionString(server, targetDatabase, user, pass)))
                        {
                            await targetConn.OpenAsync(cancellationToken).ConfigureAwait(false);

                            // Check if it already exists
                            bool tableExists = await targetConn.ExecuteScalarAsync<int>(
                                new CommandDefinition("SELECT COUNT(*) FROM sys.tables WHERE name = @name", new { name = targetTableName }, cancellationToken: cancellationToken))
                                .ConfigureAwait(false) > 0;

                            if (!tableExists)
                            {
                                try
                                {
                                    string copySql = $"SELECT * INTO [{safeTargetDb}].[dbo].[{targetTableName}] FROM [{safeTemplateDb}].{sourceTableName}";
                                    await targetConn.ExecuteAsync(new CommandDefinition(copySql, cancellationToken: cancellationToken)).ConfigureAwait(false);
                                    _logger.LogInfo("Copied base schema table {TableName} from {TemplateDb}", targetTableName, templateDatabase);
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException)
                                {
                                    _logger.LogWarning("Failed to copy base table {TableName}: {ErrorMessage}", table, ex.Message);
                                }
                            }
                        }
                        currentStep++;
                    }

                    // 3. Process each SQL file
                    bool skipAll = false;
                    bool recreateAll = false;
                    RbFieldsMetadataLookup? rbFieldsLookup = null;
                    bool rbFieldsLookupLoaded = false;

                    for (int fileIdx = 0; fileIdx < allFilesToProcess.Count; fileIdx++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        var workItem = allFilesToProcess[fileIdx];
                        string file = workItem.FilePath;
                        string fileName = Path.GetFileName(file);
                        int fileNumber = fileIdx + 1;
                        int totalFiles = allFilesToProcess.Count;

                        long fileLengthBytes = 0;
                        long fileLengthKb = 0;
                        try
                        {
                            fileLengthBytes = new FileInfo(file).Length;
                            fileLengthKb = Math.Max(1, fileLengthBytes / 1024);
                        }
                        catch { }

                        progressCallback(new ViewModels.ImportProgressInfo
                        {
                            IsIndeterminate = false,
                            Percentage = ((double)currentStep / totalSteps) * 100,
                            Message = $"Inspecting {fileName} ({fileNumber}/{totalFiles})...",
                            Details = fileLengthKb > 0 ? $"{fileLengthKb:N0} KB" : null
                        });

                        var inspectWatch = Stopwatch.StartNew();
                        var headerInfo = await SqlImportBulkReader.InspectImportFileHeaderAsync(file, maxSampleRows: 2000, cancellationToken).ConfigureAwait(false);

                        var parsed = new ParsedSql
                        {
                            TableName = !string.IsNullOrWhiteSpace(headerInfo.TargetTableName)
                                ? headerInfo.TargetTableName!
                                : (workItem.DefaultTableName ?? string.Empty)
                        };
                        parsed.Statements.AddRange(headerInfo.SampleStatements);

                        string displayTable = string.IsNullOrWhiteSpace(parsed.TableName) ? fileName : parsed.TableName;
                        _logger.LogInfo(
                            "Processing file {FileNumber}/{TotalFiles}: {FileName} ({FileSizeKB:N0} KB), TargetTable={TableName}, IsMetadata={IsMetadata}, HeaderInspectMs={InspectMs}",
                            fileNumber, totalFiles, fileName, fileLengthKb, displayTable, workItem.IsMetadataSql, inspectWatch.ElapsedMilliseconds);

                        bool skipFileExecution = false;
                        bool createdNewTableForThisFile = false;

                        using (var targetConn = new SqlConnection(GetConnectionString(server, targetDatabase, user, pass)))
                        {
                            await targetConn.OpenAsync(cancellationToken).ConfigureAwait(false);

                            // Load target RB_FIELDS metadata (types & descriptions) right before processing non-metadata tables
                            if (!workItem.IsMetadataSql && !rbFieldsLookupLoaded)
                            {
                                rbFieldsLookup = await LoadRbFieldsMetadataLookupAsync(targetConn, cancellationToken).ConfigureAwait(false);
                                rbFieldsLookupLoaded = true;
                                if (rbFieldsLookup != null && rbFieldsLookup.HasEntries)
                                {
                                    _logger.LogInfo("Loaded RB_FIELDS metadata lookup from {TargetDb}: {FieldCount} fields", targetDatabase, rbFieldsLookup.Count);
                                }
                                else
                                {
                                    _logger.LogDebug("RB_FIELDS metadata table unavailable or empty in {TargetDb}", targetDatabase);
                                }
                            }

                            var skippedColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            bool tableExists = false;

                            if (!string.IsNullOrEmpty(parsed.TableName))
                            {
                                // Copy or create table structure if it doesn't exist
                                tableExists = await targetConn.ExecuteScalarAsync<int>(
                                    new CommandDefinition("SELECT COUNT(*) FROM sys.tables WHERE name = @name", new { name = parsed.TableName }, cancellationToken: cancellationToken))
                                    .ConfigureAwait(false) > 0;

                                if (tableExists)
                                {
                                    Services.ExistingTableAction action;
                                    if (skipAll)
                                    {
                                        action = Services.ExistingTableAction.Skip;
                                    }
                                    else if (recreateAll)
                                    {
                                        action = Services.ExistingTableAction.Recreate;
                                    }
                                    else
                                    {
                                        action = await tableExistsPromptCallback(parsed.TableName).ConfigureAwait(false);
                                        if (action == Services.ExistingTableAction.SkipAll)
                                        {
                                            skipAll = true;
                                            action = Services.ExistingTableAction.Skip;
                                        }
                                        else if (action == Services.ExistingTableAction.RecreateAll)
                                        {
                                            recreateAll = true;
                                            action = Services.ExistingTableAction.Recreate;
                                        }
                                    }

                                    if (action == Services.ExistingTableAction.Skip)
                                    {
                                        skipFileExecution = true;
                                        _logger.LogInfo("Skipping existing table {TableName} ({FileName}) per user selection", parsed.TableName, fileName);
                                    }
                                    else if (action == Services.ExistingTableAction.Recreate)
                                    {
                                        progressCallback(new ViewModels.ImportProgressInfo
                                        {
                                            IsIndeterminate = false,
                                            Percentage = ((double)currentStep / totalSteps) * 100,
                                            Message = $"Recreating structure for {parsed.TableName}..."
                                        });

                                        // Drop the existing table
                                        string safeDropTable = parsed.TableName.Replace("]", "]]");
                                        await targetConn.ExecuteAsync(new CommandDefinition($"DROP TABLE [{safeTargetDb}].[dbo].[{safeDropTable}]", cancellationToken: cancellationToken)).ConfigureAwait(false);

                                        // Recreate structure
                                        skippedColumns = await CreateTargetTableStructureAsync(
                                            targetConn,
                                            safeTargetDb,
                                            safeTemplateDb,
                                            templateDatabase,
                                            parsed,
                                            confirmInferredTypes,
                                            fieldsCsvOptions,
                                            workItem.IsMetadataSql ? null : rbFieldsLookup,
                                            workItem.IsMetadataSql,
                                            missingColumnsPromptCallback,
                                            cancellationToken).ConfigureAwait(false);
                                        createdNewTableForThisFile = true;
                                        _logger.LogInfo("Recreated structure for {TableName} (SkippedColumns={SkippedCount})", parsed.TableName, skippedColumns.Count);
                                    }
                                    else
                                    {
                                        _logger.LogInfo("Appending data to existing table {TableName}", parsed.TableName);
                                    }
                                }
                                else
                                {
                                    progressCallback(new ViewModels.ImportProgressInfo
                                    {
                                        IsIndeterminate = false,
                                        Percentage = ((double)currentStep / totalSteps) * 100,
                                        Message = hasTemplateDb
                                            ? $"Copying structure for {parsed.TableName}..."
                                            : $"Creating structure for {parsed.TableName}..."
                                    });

                                    skippedColumns = await CreateTargetTableStructureAsync(
                                        targetConn,
                                        safeTargetDb,
                                        safeTemplateDb,
                                        templateDatabase,
                                        parsed,
                                        confirmInferredTypes,
                                        fieldsCsvOptions,
                                        workItem.IsMetadataSql ? null : rbFieldsLookup,
                                        workItem.IsMetadataSql,
                                        missingColumnsPromptCallback,
                                        cancellationToken).ConfigureAwait(false);
                                    createdNewTableForThisFile = true;
                                    _logger.LogInfo("Created new table structure for {TableName} (SkippedColumns={SkippedCount})", parsed.TableName, skippedColumns.Count);
                                }

                                // Only run version-mismatch validation when template schema differs from source or when appending to a pre-existing table;
                                // freshly created/recreated non-template tables already match the file's columns and any missing dictionary prompts.
                                if (!skipFileExecution && (hasTemplateDb || (tableExists && !createdNewTableForThisFile)))
                                {
                                    var mismatchSkipped = await ValidateAndResolveVersionMismatchesAsync(
                                        targetConn,
                                        parsed,
                                        fieldsCsvOptions,
                                        workItem.IsMetadataSql ? null : rbFieldsLookup,
                                        missingColumnsPromptCallback,
                                        cancellationToken).ConfigureAwait(false);
                                    foreach (var col in mismatchSkipped)
                                    {
                                        skippedColumns.Add(col);
                                    }
                                }
                            }

                            if (!skipFileExecution)
                            {
                                bool useTSqlFallback =
                                    string.IsNullOrEmpty(parsed.TableName) ||
                                    !headerInfo.HasInserts ||
                                    !headerInfo.HasOnlyBulkSafeStatements;

                                if (useTSqlFallback && !string.IsNullOrEmpty(headerInfo.FallbackReason))
                                {
                                    _logger.LogInfo("Using batched T-SQL execution for {TableName}: {Reason}", displayTable, headerInfo.FallbackReason);
                                }

                                if (!useTSqlFallback)
                                {
                                    var bulkWatch = Stopwatch.StartNew();
                                    using var bulkTransaction = (SqlTransaction)await targetConn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                                    try
                                    {
                                        string safeTargetTable = parsed.TableName.Replace("]", "]]");
                                        const string targetColSql = @"
                                            SELECT
                                                c.name AS ColumnName,
                                                TYPE_NAME(c.user_type_id) AS TypeName,
                                                c.is_nullable AS IsNullable,
                                                c.is_identity AS IsIdentity,
                                                c.is_computed AS IsComputed
                                            FROM sys.columns c
                                            WHERE c.object_id = OBJECT_ID(@TableName)
                                            ORDER BY c.column_id";

                                        var targetColRows = (await targetConn.QueryAsync(
                                            new CommandDefinition(targetColSql, new { TableName = $"dbo.{parsed.TableName}" }, transaction: bulkTransaction, cancellationToken: cancellationToken))
                                            .ConfigureAwait(false)).ToList();

                                        var targetColumnsByName = new Dictionary<string, BulkTargetColumn>(StringComparer.OrdinalIgnoreCase);
                                        var targetInsertableOrder = new List<string>();
                                        foreach (var tc in targetColRows)
                                        {
                                            string colName = (string)tc.ColumnName;
                                            string typeName = (string)tc.TypeName;
                                            bool isNullable = Convert.ToBoolean(tc.IsNullable);
                                            bool isIdentity = Convert.ToBoolean(tc.IsIdentity);
                                            bool isComputed = Convert.ToBoolean(tc.IsComputed);
                                            if (isIdentity || isComputed)
                                            {
                                                continue;
                                            }
                                            var bulkCol = new BulkTargetColumn(colName, typeName, isNullable);
                                            targetColumnsByName[colName] = bulkCol;
                                            targetInsertableOrder.Add(colName);
                                        }

                                        // Determine source column order: CREATE VIEW column list -> explicit INSERT column list -> table columns
                                        IReadOnlyList<string>? sourceOrder = headerInfo.ViewColumns;
                                        if (sourceOrder == null || sourceOrder.Count == 0)
                                        {
                                            foreach (string sampleStmt in parsed.Statements)
                                            {
                                                var colMatch = InsertColumnListRegex.Match(sampleStmt);
                                                if (colMatch.Success)
                                                {
                                                    sourceOrder = SqlImportBulkReader.SplitColumnList(colMatch.Groups[1].Value);
                                                    break;
                                                }
                                            }
                                        }

                                        var orderedOutputColumns = (sourceOrder != null && sourceOrder.Count > 0 ? sourceOrder : targetInsertableOrder)
                                            .Where(c => !skippedColumns.Contains(c) && targetColumnsByName.ContainsKey(c))
                                            .Distinct(StringComparer.OrdinalIgnoreCase)
                                            .ToList();

                                        if (orderedOutputColumns.Count == 0)
                                        {
                                            throw new BulkCopyNotEligibleException($"No matching non-skipped target columns resolved for '{parsed.TableName}'.");
                                        }

                                        _logger.LogInfo(
                                            "Executing SqlBulkCopy for {TableName} ({ColumnCount} mapped columns, FileSizeKB={FileSizeKB:N0})",
                                            displayTable, orderedOutputColumns.Count, fileLengthKb);

                                        using var bulkReader = new SqlImportBulkDataReader(
                                            file,
                                            targetColumnsByName,
                                            orderedOutputColumns,
                                            headerInfo.ViewColumns,
                                            headerInfo.ViewName,
                                            parsed.TableName,
                                            cancellationToken);

                                        using var bulkCopy = new SqlBulkCopy(targetConn, SqlBulkCopyOptions.TableLock, bulkTransaction)
                                        {
                                            DestinationTableName = $"[dbo].[{safeTargetTable}]",
                                            BatchSize = 10000,
                                            NotifyAfter = 2500,
                                            BulkCopyTimeout = 0,
                                            EnableStreaming = true
                                        };

                                        for (int colIdx = 0; colIdx < bulkReader.OutputColumns.Count; colIdx++)
                                        {
                                            bulkCopy.ColumnMappings.Add(colIdx, bulkReader.OutputColumns[colIdx].Name);
                                        }

                                        var progressWatch = Stopwatch.StartNew();
                                        long lastLogRows = 0;
                                        long lastLogMs = 0;

                                        progressCallback(new ViewModels.ImportProgressInfo
                                        {
                                            IsIndeterminate = false,
                                            Percentage = ((double)currentStep / totalSteps) * 100.0,
                                            Message = $"Importing {displayTable} ({fileNumber}/{totalFiles})...",
                                            Details = $"0 rows (0%)"
                                        });

                                        bulkCopy.SqlRowsCopied += (_, e) =>
                                        {
                                            if (cancellationToken.IsCancellationRequested)
                                            {
                                                e.Abort = true;
                                                return;
                                            }

                                            long rowsCopied = e.RowsCopied;
                                            double elapsedMs = bulkWatch.Elapsed.TotalMilliseconds;
                                            double rowsPerSec = elapsedMs > 50 ? (rowsCopied * 1000.0 / elapsedMs) : 0;
                                            double fileFraction = bulkReader.TotalFileBytes > 0
                                                ? Math.Clamp((double)bulkReader.BytesRead / bulkReader.TotalFileBytes, 0.0, 0.99)
                                                : 0.5;
                                            double overallPct = ((currentStep + fileFraction) / totalSteps) * 100.0;

                                            if (progressWatch.ElapsedMilliseconds >= 150)
                                            {
                                                progressWatch.Restart();
                                                progressCallback(new ViewModels.ImportProgressInfo
                                                {
                                                    IsIndeterminate = false,
                                                    Percentage = overallPct,
                                                    Message = $"Importing {displayTable} ({fileNumber}/{totalFiles})...",
                                                    Details = rowsPerSec > 0
                                                        ? $"{rowsCopied:N0} rows ({fileFraction * 100:0}%) — {rowsPerSec:N0} rows/sec"
                                                        : $"{rowsCopied:N0} rows ({fileFraction * 100:0}%)"
                                                });
                                            }

                                            if (rowsCopied - lastLogRows >= 50000 || (elapsedMs - lastLogMs) >= 5000)
                                            {
                                                lastLogRows = rowsCopied;
                                                lastLogMs = (long)elapsedMs;
                                                _logger.LogInfo(
                                                    "Bulk import progress for {TableName}: {RowsCopied:N0} rows ({FilePercent:0}%), {RowsPerSec:N0} rows/sec",
                                                    displayTable, rowsCopied, fileFraction * 100, rowsPerSec);
                                            }
                                        };

                                        await bulkCopy.WriteToServerAsync(bulkReader, cancellationToken).ConfigureAwait(false);
                                        await bulkTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);

                                        long rowsImported = bulkReader.RowsRead;
                                        totalRowsImported += rowsImported;
                                        double elapsedSec = bulkWatch.Elapsed.TotalSeconds;
                                        double finalRate = elapsedSec > 0.01 ? rowsImported / elapsedSec : rowsImported;

                                        if (bulkReader.CoercedValueCount > 0)
                                        {
                                            string sampleSummary = string.Join(
                                                "; ",
                                                bulkReader.CoercionSamples.Select(s =>
                                                    $"Row {s.RowNumber} {s.ColumnName}='{s.RawValue}' ({s.Reason})"));
                                            _logger.LogWarning(
                                                "Coerced {CoercedCount:N0} invalid/out-of-range values during bulk import for {TableName}. Samples: {Samples}",
                                                bulkReader.CoercedValueCount, displayTable, sampleSummary);
                                        }

                                        string detailsSummary = bulkReader.CoercedValueCount > 0
                                            ? $"{rowsImported:N0} rows (100%) — {finalRate:N0} rows/sec ({bulkReader.CoercedValueCount:N0} coerced values logged)"
                                            : $"{rowsImported:N0} rows (100%) — {finalRate:N0} rows/sec";

                                        progressCallback(new ViewModels.ImportProgressInfo
                                        {
                                            IsIndeterminate = false,
                                            Percentage = ((currentStep + 1.0) / totalSteps) * 100.0,
                                            Message = $"Imported {displayTable} ({fileNumber}/{totalFiles})",
                                            Details = detailsSummary
                                        });

                                        _logger.LogInfo(
                                            "Completed bulk import for {TableName}: {RowsImported:N0} rows in {ElapsedSeconds:F2}s ({RowsPerSec:N0} rows/sec, CoercedValues={CoercedValues:N0})",
                                            displayTable, rowsImported, elapsedSec, finalRate, bulkReader.CoercedValueCount);
                                    }
                                    catch (BulkCopyNotEligibleException bulkFallbackEx)
                                    {
                                        try
                                        {
                                            await bulkTransaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                                        }
                                        catch { }

                                        _logger.LogWarning(
                                            "Bulk copy not eligible for {TableName} ({Reason}); falling back to batched T-SQL.",
                                            displayTable, bulkFallbackEx.Message);
                                        useTSqlFallback = true;
                                    }
                                    catch (Exception ex) when (ex is OperationCanceledException || cancellationToken.IsCancellationRequested)
                                    {
                                        try
                                        {
                                            await bulkTransaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                                        }
                                        catch { }

                                        if (createdNewTableForThisFile && !string.IsNullOrEmpty(parsed.TableName))
                                        {
                                            try
                                            {
                                                string safeTable = parsed.TableName.Replace("]", "]]");
                                                await targetConn.ExecuteAsync(new CommandDefinition(
                                                    $"IF OBJECT_ID('[dbo].[{safeTable}]', 'U') IS NOT NULL DROP TABLE [dbo].[{safeTable}]",
                                                    cancellationToken: CancellationToken.None)).ConfigureAwait(false);
                                            }
                                            catch { }
                                        }

                                        throw new OperationCanceledException("Import cancelled by user.", ex, cancellationToken);
                                    }
                                    catch (Exception ex)
                                    {
                                        try
                                        {
                                            await bulkTransaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                                        }
                                        catch { }

                                        _logger.LogError(ex, "Bulk import failed for {TableName}: {ErrorMessage}", displayTable, ex.Message);
                                        throw;
                                    }
                                }

                                if (useTSqlFallback)
                                {
                                    progressCallback(new ViewModels.ImportProgressInfo
                                    {
                                        IsIndeterminate = false,
                                        Percentage = ((double)currentStep / totalSteps) * 100.0,
                                        Message = $"Parsing {fileName} ({fileNumber}/{totalFiles}) for T-SQL...",
                                        Details = fileLengthKb > 0 ? $"{fileLengthKb:N0} KB" : null
                                    });

                                    string fileContent = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
                                    var tsqlParsed = ParseSqlImportFile(fileContent, cancellationToken);
                                    if (tsqlParsed.Statements.Count > 0)
                                    {
                                        var tsqlWatch = Stopwatch.StartNew();
                                        using var transaction = (SqlTransaction)await targetConn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                                        try
                                        {
                                            var tableColumnDateTypesCache = new Dictionary<string, List<bool>>(StringComparer.OrdinalIgnoreCase);
                                            var tableColumnNamesCache = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                                            var tableHasDateColumnsCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                                            var mappedDateColumnsCache = new Dictionary<string, Dictionary<string, List<bool>>>(StringComparer.OrdinalIgnoreCase);

                                            async Task<string> ApplyJulianDateConversionIfNeededAsync(string insertStmt)
                                            {
                                                var match = InsertTableNameRegex.Match(insertStmt);
                                                if (!match.Success) return insertStmt;

                                                string tableName = match.Groups["name"].Value;
                                                if (!tableColumnDateTypesCache.TryGetValue(tableName, out List<bool>? isDateColumn))
                                                {
                                                    isDateColumn = new List<bool>();
                                                    var columnNames = new List<string>();
                                                    bool hasAnyDate = false;
                                                    try
                                                    {
                                                        string safeReadTable = tableName.Replace("]", "]]");
                                                        var cmdDef = new CommandDefinition($"SELECT TOP 0 * FROM [{safeReadTable}]", transaction: transaction, cancellationToken: cancellationToken);
                                                        using (var reader = await targetConn.ExecuteReaderAsync(cmdDef).ConfigureAwait(false))
                                                        {
                                                            for (int i = 0; i < reader.FieldCount; i++)
                                                            {
                                                                string typeName = reader.GetDataTypeName(i).ToLowerInvariant();
                                                                bool isDate = typeName == "datetime" || typeName == "date" || typeName == "datetime2" || typeName == "smalldatetime";
                                                                if (isDate) hasAnyDate = true;
                                                                isDateColumn.Add(isDate);
                                                                columnNames.Add(reader.GetName(i));
                                                            }
                                                        }
                                                        tableColumnDateTypesCache[tableName] = isDateColumn;
                                                        tableColumnNamesCache[tableName] = columnNames;
                                                        tableHasDateColumnsCache[tableName] = hasAnyDate;
                                                    }
                                                    catch (Exception ex) when (ex is not OperationCanceledException)
                                                    {
                                                        tableColumnDateTypesCache[tableName] = new List<bool>();
                                                        tableColumnNamesCache[tableName] = new List<string>();
                                                        tableHasDateColumnsCache[tableName] = false;
                                                    }
                                                }

                                                if (tableHasDateColumnsCache.TryGetValue(tableName, out bool tableHasDates) && tableHasDates && isDateColumn != null && isDateColumn.Count > 0)
                                                {
                                                    List<bool> mappedIsDateColumn = isDateColumn;
                                                    var colMatch = InsertColumnListRegex.Match(insertStmt);
                                                    if (colMatch.Success && tableColumnNamesCache.TryGetValue(tableName, out var columnNames) && columnNames.Count > 0)
                                                    {
                                                        string colsStr = colMatch.Groups[1].Value;
                                                        if (!mappedDateColumnsCache.TryGetValue(tableName, out var tableColListCache))
                                                        {
                                                            tableColListCache = new Dictionary<string, List<bool>>(StringComparer.OrdinalIgnoreCase);
                                                            mappedDateColumnsCache[tableName] = tableColListCache;
                                                        }

                                                        if (!tableColListCache.TryGetValue(colsStr, out var cachedMapping))
                                                        {
                                                            var cols = colsStr.Split(',').Select(c => c.Trim().Trim('[', ']', '"', '\''));
                                                            cachedMapping = new List<bool>();
                                                            foreach (var c in cols)
                                                            {
                                                                int idx = columnNames.FindIndex(tc => tc.Equals(c, StringComparison.OrdinalIgnoreCase));
                                                                cachedMapping.Add(idx >= 0 && idx < isDateColumn.Count && isDateColumn[idx]);
                                                            }
                                                            tableColListCache[colsStr] = cachedMapping;
                                                        }

                                                        mappedIsDateColumn = cachedMapping;
                                                    }

                                                    return ProcessJulianDatesInInsert(insertStmt, mappedIsDateColumn);
                                                }

                                                return insertStmt;
                                            }

                                            var batches = GroupStatementsIntoBatches(tsqlParsed.Statements);
                                            int totalStatements = batches.Sum(b => b.Statements.Count);
                                            int executedStatements = 0;
                                            int lastLoggedStatements = 0;
                                            long lastLoggedMs = 0;
                                            var progressWatch = Stopwatch.StartNew();

                                            _logger.LogInfo(
                                                "Executing T-SQL script for {TableName}: {TotalStatements} statements across {BatchCount} batches",
                                                displayTable, totalStatements, batches.Count);

                                            void ReportExecutionProgress(bool force)
                                            {
                                                if (!force && progressWatch.ElapsedMilliseconds < 150) return;
                                                double fileFraction = totalStatements > 0 ? (double)executedStatements / totalStatements : 1.0;
                                                double overallPct = ((currentStep + fileFraction) / totalSteps) * 100.0;
                                                double filePct = fileFraction * 100.0;
                                                progressCallback(new ViewModels.ImportProgressInfo
                                                {
                                                    IsIndeterminate = false,
                                                    Percentage = overallPct,
                                                    Message = $"Importing {displayTable} ({fileNumber}/{totalFiles})...",
                                                    Details = $"{executedStatements:N0} / {totalStatements:N0} statements ({filePct:0}%)"
                                                });
                                                progressWatch.Restart();

                                                long elapsedMs = tsqlWatch.ElapsedMilliseconds;
                                                if (executedStatements - lastLoggedStatements >= 500 || elapsedMs - lastLoggedMs >= 5000)
                                                {
                                                    lastLoggedStatements = executedStatements;
                                                    lastLoggedMs = elapsedMs;
                                                    _logger.LogInfo(
                                                        "T-SQL fallback progress for {TableName}: {ExecutedStatements:N0} / {TotalStatements:N0} statements ({FilePercent:0}%)",
                                                        displayTable, executedStatements, totalStatements, filePct);
                                                }
                                            }

                                            ReportExecutionProgress(force: true);

                                            foreach (var batch in batches)
                                            {
                                                cancellationToken.ThrowIfCancellationRequested();

                                                if (!batch.IsBatchedInserts)
                                                {
                                                    string soloStmt = skippedColumns.Count > 0
                                                        ? FilterSkippedColumnsFromCreateView(batch.CombinedSql, skippedColumns)
                                                        : batch.CombinedSql;

                                                    await ExecuteSingleStatementWithRecoveryAsync(
                                                        targetConn,
                                                        transaction,
                                                        soloStmt,
                                                        parsed.TableName,
                                                        fieldsCsvOptions,
                                                        workItem.IsMetadataSql ? null : rbFieldsLookup,
                                                        missingColumnsPromptCallback,
                                                        cancellationToken).ConfigureAwait(false);
                                                }
                                                else
                                                {
                                                    bool anyChanged = false;
                                                    var preparedBatchStmts = new List<string>(batch.Statements.Count);
                                                    foreach (var insertStmt in batch.Statements)
                                                    {
                                                        cancellationToken.ThrowIfCancellationRequested();
                                                        string converted = await ApplyJulianDateConversionIfNeededAsync(insertStmt).ConfigureAwait(false);
                                                        if (!ReferenceEquals(converted, insertStmt))
                                                        {
                                                            anyChanged = true;
                                                        }
                                                        preparedBatchStmts.Add(converted);
                                                    }

                                                    if (preparedBatchStmts.Count == 1)
                                                    {
                                                        await ExecuteSingleStatementWithRecoveryAsync(
                                                            targetConn,
                                                            transaction,
                                                            preparedBatchStmts[0],
                                                            parsed.TableName,
                                                            fieldsCsvOptions,
                                                            workItem.IsMetadataSql ? null : rbFieldsLookup,
                                                            missingColumnsPromptCallback,
                                                            cancellationToken).ConfigureAwait(false);
                                                    }
                                                    else
                                                    {
                                                        string effectiveCombinedSql = anyChanged
                                                            ? string.Join(";\n", preparedBatchStmts)
                                                            : batch.CombinedSql;
                                                        string batchSql = $"SAVE TRANSACTION __sms_batch;\n{effectiveCombinedSql}";
                                                        try
                                                        {
                                                            await targetConn.ExecuteAsync(new CommandDefinition(
                                                                batchSql,
                                                                transaction: transaction,
                                                                commandTimeout: 120,
                                                                cancellationToken: cancellationToken)).ConfigureAwait(false);
                                                        }
                                                        catch (SqlException batchEx) when (!cancellationToken.IsCancellationRequested)
                                                        {
                                                            // Roll back to savepoint and replay individually to pinpoint the exact failing statement
                                                            int rolledBack = 0;
                                                            try
                                                            {
                                                                rolledBack = await targetConn.ExecuteScalarAsync<int>(new CommandDefinition(
                                                                    "IF XACT_STATE() = 1 BEGIN ROLLBACK TRANSACTION __sms_batch; SELECT 1; END ELSE SELECT 0;",
                                                                    transaction: transaction,
                                                                    cancellationToken: cancellationToken)).ConfigureAwait(false);
                                                            }
                                                            catch { }

                                                            if (rolledBack == 1)
                                                            {
                                                                foreach (var singleStmt in preparedBatchStmts)
                                                                {
                                                                    cancellationToken.ThrowIfCancellationRequested();
                                                                    await ExecuteSingleStatementWithRecoveryAsync(
                                                                        targetConn,
                                                                        transaction,
                                                                        singleStmt,
                                                                        parsed.TableName,
                                                                        fieldsCsvOptions,
                                                                        workItem.IsMetadataSql ? null : rbFieldsLookup,
                                                                        missingColumnsPromptCallback,
                                                                        cancellationToken).ConfigureAwait(false);
                                                                }
                                                            }
                                                            else
                                                            {
                                                                _logger.LogError(batchEx, "Batch execution failed (unrecoverable transaction state) for {TableName}", displayTable);
                                                                throw new Exception($"{batchEx.Message}\n\nTable: {displayTable}", batchEx);
                                                            }
                                                        }
                                                    }
                                                }

                                                executedStatements += batch.Statements.Count;
                                                ReportExecutionProgress(force: false);
                                            }

                                            ReportExecutionProgress(force: true);
                                            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

                                            _logger.LogInfo(
                                                "Completed T-SQL script for {TableName}: {ExecutedStatements} statements in {ElapsedSeconds:F2}s",
                                                displayTable, executedStatements, tsqlWatch.Elapsed.TotalSeconds);
                                        }
                                        catch (Exception ex) when (ex is OperationCanceledException || cancellationToken.IsCancellationRequested)
                                        {
                                            try
                                            {
                                                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                                            }
                                            catch { }

                                            if (createdNewTableForThisFile && !string.IsNullOrEmpty(parsed.TableName))
                                            {
                                                try
                                                {
                                                    string safeTable = parsed.TableName.Replace("]", "]]");
                                                    await targetConn.ExecuteAsync(new CommandDefinition(
                                                        $"IF OBJECT_ID('[dbo].[{safeTable}]', 'U') IS NOT NULL DROP TABLE [dbo].[{safeTable}]",
                                                        cancellationToken: CancellationToken.None)).ConfigureAwait(false);
                                                }
                                                catch { }
                                            }

                                            throw new OperationCanceledException("Import cancelled by user.", ex, cancellationToken);
                                        }
                                        catch
                                        {
                                            try
                                            {
                                                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                                            }
                                            catch { }
                                            throw;
                                        }
                                    }
                                }
                            }
                        }

                        currentStep++;
                    }

                    _logger.LogInfo(
                        "Import session completed successfully: TargetDb={TargetDb}, FilesProcessed={FileCount}, TotalBulkRows={TotalRows:N0}, TotalElapsedSeconds={ElapsedSeconds:F2}",
                        targetDatabase, allFilesToProcess.Count, totalRowsImported, importStopwatch.Elapsed.TotalSeconds);

                    progressCallback(new ViewModels.ImportProgressInfo
                    {
                        IsIndeterminate = false,
                        Percentage = 100,
                        Message = "Import completed successfully.",
                        Details = null
                    });
                }
                catch (OperationCanceledException)
                {
                    _logger.LogInfo("PerformImportProcessAsync cancelled by user.");
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError("PerformImportProcessAsync Error", ex);
                    throw;
                }
            }, cancellationToken).ConfigureAwait(false);
        }

        private async Task ExecuteSingleStatementWithRecoveryAsync(
            SqlConnection targetConn,
            SqlTransaction transaction,
            string processedStmt,
            string? targetTableName,
            FieldsCsvImportOptions? fieldsCsvOptions,
            RbFieldsMetadataLookup? rbFieldsLookup,
            Func<string, List<Models.MissingColumnInfo>, bool, Task<Models.MissingColumnDialogResult>> missingColumnsPromptCallback,
            CancellationToken cancellationToken)
        {
            try
            {
                await targetConn.ExecuteAsync(new CommandDefinition(
                    processedStmt,
                    transaction: transaction,
                    commandTimeout: 120,
                    cancellationToken: cancellationToken)).ConfigureAwait(false);
            }
            catch (SqlException sqlEx) when (sqlEx.Number == 207 && !cancellationToken.IsCancellationRequested)
            {
                // Error 207: Invalid column name.
                var viewMatch = CreateViewFullRegex.Match(processedStmt);
                if (viewMatch.Success)
                {
                    string viewColsStr = viewMatch.Groups[1].Value;
                    string tableName = viewMatch.Groups[2].Value;
                    var viewCols = viewColsStr.Split(',').Select(c => c.Trim().Trim('[', ']')).ToList();

                    var existingCols = new List<string>();
                    try
                    {
                        string safeTable = tableName.Replace("]", "]]");
                        var cmdDef = new CommandDefinition($"SELECT TOP 0 * FROM [{safeTable}]", transaction: transaction, cancellationToken: cancellationToken);
                        using (var reader = await targetConn.ExecuteReaderAsync(cmdDef).ConfigureAwait(false))
                        {
                            for (int i = 0; i < reader.FieldCount; i++)
                            {
                                existingCols.Add(reader.GetName(i));
                            }
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        throw new Exception($"{sqlEx.Message}\n\nStatement: {FormatStatementErrorSnippet(processedStmt)}", sqlEx);
                    }

                    var missingColsInfo = new List<Models.MissingColumnInfo>();
                    foreach (var col in viewCols)
                    {
                        bool existsInTarget = existingCols.Any(c => c.Equals(col, StringComparison.OrdinalIgnoreCase));
                        if (!existsInTarget)
                        {
                            missingColsInfo.Add(new Models.MissingColumnInfo
                            {
                                ColumnName = col,
                                Description = ResolveFieldDescription(tableName, col, fieldsCsvOptions, rbFieldsLookup),
                                IsInSource = true,
                                IsInTarget = false,
                                ShouldImport = true,
                                SuggestedDataType = "varchar(max)"
                            });
                        }
                    }

                    if (missingColsInfo.Count > 0)
                    {
                        var dialogResult = await missingColumnsPromptCallback(tableName, missingColsInfo, false).ConfigureAwait(false);

                        if (dialogResult.Action == Models.MissingColumnAction.Cancel)
                        {
                            _logger.LogWarning("User cancelled import during Missing Columns dialog.");
                            throw new OperationCanceledException("Import cancelled by user due to missing columns.", cancellationToken);
                        }

                        var colsToKeepInView = new List<string>();
                        foreach (var col in viewCols)
                        {
                            var missingInfo = dialogResult.Columns.FirstOrDefault(c => c.ColumnName.Equals(col, StringComparison.OrdinalIgnoreCase));
                            if (missingInfo != null)
                            {
                                if (missingInfo.ShouldImport)
                                {
                                    string safeTable = tableName.Replace("]", "]]");
                                    string safeCol = col.Replace("]", "]]");
                                    string addColSql = $"ALTER TABLE [{safeTable}] ADD [{safeCol}] {missingInfo.SuggestedDataType}";
                                    await targetConn.ExecuteAsync(new CommandDefinition(addColSql, transaction: transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
                                    colsToKeepInView.Add(col);
                                }
                            }
                            else
                            {
                                colsToKeepInView.Add(col);
                            }
                        }

                        string reconstructedStmt = CreateViewReconstructRegex.Replace(processedStmt, $"${{1}}{string.Join(",", colsToKeepInView)}${{2}}");

                        try
                        {
                            _logger.LogDebug("Executing reconstructed CREATE VIEW statement: {Sql}", reconstructedStmt);
                            await targetConn.ExecuteAsync(new CommandDefinition(reconstructedStmt, transaction: transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
                            _logger.LogInfo("Successfully created view after resolving missing columns.");
                        }
                        catch (Exception ex2) when (ex2 is not OperationCanceledException)
                        {
                            _logger.LogError(ex2, "Statement failed after resolving columns: {Sql}", reconstructedStmt);
                            throw new Exception($"{ex2.Message}\n\nStatement: {FormatStatementErrorSnippet(reconstructedStmt)}", ex2);
                        }
                    }
                    else
                    {
                        _logger.LogError(sqlEx, "Statement failed (could not parse missing columns): {Sql}", processedStmt);
                        throw new Exception($"{sqlEx.Message}\n\nStatement: {FormatStatementErrorSnippet(processedStmt)}", sqlEx);
                    }
                }
                else
                {
                    _logger.LogError(sqlEx, "Statement failed (regex match failed for view creation): {Sql}", processedStmt);
                    throw new Exception($"{sqlEx.Message}\n\nStatement: {FormatStatementErrorSnippet(processedStmt)}", sqlEx);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Statement failed: {Sql}", processedStmt);
                throw new Exception($"{ex.Message}\n\nStatement: {FormatStatementErrorSnippet(processedStmt)}", ex);
            }
        }

        private static string FormatStatementErrorSnippet(string sql, int maxLen = 200)
        {
            if (string.IsNullOrWhiteSpace(sql)) return string.Empty;

            string singleLine = sql.Replace("\r", " ").Replace("\n", " ").Trim();
            if (singleLine.Length <= maxLen) return singleLine;
            return singleLine.Substring(0, maxLen) + "...";
        }

        private static string NormalizeImportFilePath(string path)
        {
            try
            {
                return Path.GetFullPath(path.Trim());
            }
            catch
            {
                return path.Trim();
            }
        }

        private sealed record ImportFileWorkItem(string FilePath, string? DefaultTableName, bool IsMetadataSql);

        private sealed class RbFieldsMetadataLookup
        {
            private readonly Dictionary<(string Table, string Field), string> _typeByTableAndField =
                new Dictionary<(string Table, string Field), string>(TableFieldTupleComparer.Instance);
            private readonly Dictionary<string, string> _typeByField =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            private readonly Dictionary<(string Table, string Field), string> _descByTableAndField =
                new Dictionary<(string Table, string Field), string>(TableFieldTupleComparer.Instance);
            private readonly Dictionary<string, string> _descByField =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            public bool HasEntries => _typeByTableAndField.Count > 0 || _typeByField.Count > 0;
            public bool HasAnyMetadata => HasEntries || _descByTableAndField.Count > 0 || _descByField.Count > 0;
            public int Count => Math.Max(_typeByField.Count, _descByField.Count);

            public void Add(string? tableName, string fieldName, string? rbType, string? description)
            {
                string trimmedField = fieldName.Trim();
                if (string.IsNullOrEmpty(trimmedField)) return;

                string trimmedTable = (tableName ?? string.Empty).Trim();

                if (!string.IsNullOrWhiteSpace(rbType))
                {
                    string trimmedType = rbType.Trim();
                    if (!string.IsNullOrEmpty(trimmedTable))
                    {
                        _typeByTableAndField[(trimmedTable, trimmedField)] = trimmedType;
                    }
                    _typeByField.TryAdd(trimmedField, trimmedType);
                }

                if (!string.IsNullOrWhiteSpace(description))
                {
                    string trimmedDesc = description.Trim();
                    if (!string.IsNullOrEmpty(trimmedTable))
                    {
                        _descByTableAndField[(trimmedTable, trimmedField)] = trimmedDesc;
                    }
                    _descByField.TryAdd(trimmedField, trimmedDesc);
                }
            }

            public bool TryGetType(string? tableName, string fieldName, out string rbType)
            {
                if (!string.IsNullOrWhiteSpace(tableName) &&
                    _typeByTableAndField.TryGetValue((tableName.Trim(), fieldName.Trim()), out rbType!))
                {
                    return true;
                }
                return _typeByField.TryGetValue(fieldName.Trim(), out rbType!);
            }

            public string? TryGetDescription(string? tableName, string fieldName)
            {
                if (string.IsNullOrWhiteSpace(fieldName)) return null;

                if (!string.IsNullOrWhiteSpace(tableName) &&
                    _descByTableAndField.TryGetValue((tableName.Trim(), fieldName.Trim()), out string? desc))
                {
                    return desc;
                }
                return _descByField.TryGetValue(fieldName.Trim(), out desc) ? desc : null;
            }

            private sealed class TableFieldTupleComparer : IEqualityComparer<(string Table, string Field)>
            {
                public static readonly TableFieldTupleComparer Instance = new TableFieldTupleComparer();

                public bool Equals((string Table, string Field) x, (string Table, string Field) y) =>
                    string.Equals(x.Table, y.Table, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(x.Field, y.Field, StringComparison.OrdinalIgnoreCase);

                public int GetHashCode((string Table, string Field) obj) =>
                    HashCode.Combine(
                        StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Table),
                        StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Field));
            }
        }

        private static string ResolveFieldDescription(
            string? tableName,
            string columnName,
            FieldsCsvImportOptions? fieldsCsvOptions,
            RbFieldsMetadataLookup? rbFieldsLookup)
        {
            if (fieldsCsvOptions != null &&
                fieldsCsvOptions.Entries.TryGetValue(columnName, out var dictEntry) &&
                !string.IsNullOrWhiteSpace(dictEntry.DescriptionEn))
            {
                return dictEntry.DescriptionEn.Trim();
            }

            string? rbDesc = rbFieldsLookup?.TryGetDescription(tableName, columnName);
            return !string.IsNullOrWhiteSpace(rbDesc) ? rbDesc.Trim() : string.Empty;
        }

        private static async Task<RbFieldsMetadataLookup?> LoadRbFieldsMetadataLookupAsync(SqlConnection conn, CancellationToken cancellationToken)
        {
            bool exists = await conn.ExecuteScalarAsync<int>(
                new CommandDefinition("SELECT CASE WHEN OBJECT_ID('dbo.RB_FIELDS', 'U') IS NOT NULL THEN 1 ELSE 0 END", cancellationToken: cancellationToken))
                .ConfigureAwait(false) == 1;
            if (!exists) return null;

            var colNames = (await conn.QueryAsync<string>(
                new CommandDefinition("SELECT c.name FROM sys.columns c WHERE c.object_id = OBJECT_ID('dbo.RB_FIELDS')", cancellationToken: cancellationToken))
                .ConfigureAwait(false))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (!colNames.Contains("F1453") || (!colNames.Contains("F1458") && !colNames.Contains("F1454")))
            {
                return null;
            }

            string tableExpr = colNames.Contains("F1452") ? "F1452" : "CAST(NULL AS NVARCHAR(255))";
            string typeExpr = colNames.Contains("F1458") ? "F1458" : "CAST(NULL AS NVARCHAR(255))";
            string descExpr = colNames.Contains("F1454") ? "F1454" : "CAST(NULL AS NVARCHAR(MAX))";

            string sql = $"SELECT {tableExpr} AS TableName, F1453 AS FieldName, {typeExpr} AS FieldType, {descExpr} AS FieldDescription FROM [dbo].[RB_FIELDS]";

            var lookup = new RbFieldsMetadataLookup();
            var rows = await conn.QueryAsync(new CommandDefinition(sql, cancellationToken: cancellationToken)).ConfigureAwait(false);
            foreach (var row in rows)
            {
                string? fieldName = row.FieldName?.ToString();
                string? fieldType = row.FieldType?.ToString();
                string? fieldDesc = row.FieldDescription?.ToString();
                string? tableName = row.TableName?.ToString();
                if (!string.IsNullOrWhiteSpace(fieldName) &&
                    (!string.IsNullOrWhiteSpace(fieldType) || !string.IsNullOrWhiteSpace(fieldDesc)))
                {
                    lookup.Add(tableName, fieldName, fieldType, fieldDesc);
                }
            }
            return lookup.HasAnyMetadata ? lookup : null;
        }

        private async Task PopulateMetadataTablesFromDictionaryAsync(
            string server,
            string targetDatabase,
            string? user,
            string? pass,
            IReadOnlyDictionary<string, Services.FieldDictionaryEntry> entries,
            CancellationToken cancellationToken)
        {
            using var targetConn = new SqlConnection(GetConnectionString(server, targetDatabase, user, pass));
            await targetConn.OpenAsync(cancellationToken);

            bool rbFieldsExists = await targetConn.ExecuteScalarAsync<int>(
                new CommandDefinition("SELECT COUNT(*) FROM sys.tables WHERE name = 'RB_FIELDS'", cancellationToken: cancellationToken)) > 0;
            if (!rbFieldsExists)
            {
                const string createRbFields = @"
                    CREATE TABLE [dbo].[RB_FIELDS] (
                        [F1452] VARCHAR(64) NOT NULL,
                        [F1453] VARCHAR(64) NOT NULL,
                        [F1454] VARCHAR(255) NULL,
                        [F1458] VARCHAR(32) NULL
                    );";
                await targetConn.ExecuteAsync(new CommandDefinition(createRbFields, cancellationToken: cancellationToken));

                var dtFields = new DataTable();
                dtFields.Columns.Add("F1452", typeof(string));
                dtFields.Columns.Add("F1453", typeof(string));
                dtFields.Columns.Add("F1454", typeof(string));
                dtFields.Columns.Add("F1458", typeof(string));

                var distinctTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var entry in entries.Values)
                {
                    string rbType = FieldDictionarySqlTypeMapper.MapToRbFieldsType(entry.Type);
                    string desc = (entry.DescriptionEn ?? string.Empty).Trim();
                    if (desc.Length > 255) desc = desc.Substring(0, 255);

                    if (entry.TableFlags.Count == 0)
                    {
                        dtFields.Rows.Add(string.Empty, entry.Field, desc, rbType);
                    }
                    else
                    {
                        foreach (var dctName in entry.TableFlags.Keys)
                        {
                            string physTable = Services.DictionaryTableMapper.GetPrimarySqlTableForDct(dctName);
                            if (!string.IsNullOrEmpty(physTable))
                            {
                                distinctTables.Add(physTable);
                                dtFields.Rows.Add(physTable, entry.Field, desc, rbType);
                            }
                        }
                    }
                }

                using var bulkFields = new SqlBulkCopy(targetConn) { DestinationTableName = "[dbo].[RB_FIELDS]" };
                await bulkFields.WriteToServerAsync(dtFields, cancellationToken);

                bool rbTablesExists = await targetConn.ExecuteScalarAsync<int>(
                    new CommandDefinition("SELECT COUNT(*) FROM sys.tables WHERE name = 'RB_TABLES'", cancellationToken: cancellationToken)) > 0;
                if (!rbTablesExists && distinctTables.Count > 0)
                {
                    const string createRbTables = @"
                        CREATE TABLE [dbo].[RB_TABLES] (
                            [F1452] VARCHAR(64) NOT NULL,
                            [F1454] VARCHAR(255) NULL
                        );";
                    await targetConn.ExecuteAsync(new CommandDefinition(createRbTables, cancellationToken: cancellationToken));

                    var dtTables = new DataTable();
                    dtTables.Columns.Add("F1452", typeof(string));
                    dtTables.Columns.Add("F1454", typeof(string));
                    foreach (var t in distinctTables.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                    {
                        dtTables.Rows.Add(t, t);
                    }

                    using var bulkTables = new SqlBulkCopy(targetConn) { DestinationTableName = "[dbo].[RB_TABLES]" };
                    await bulkTables.WriteToServerAsync(dtTables, cancellationToken);
                }
            }
        }

        private async Task<HashSet<string>> CreateTargetTableStructureAsync(
            SqlConnection targetConn,
            string safeTargetDb,
            string? safeTemplateDb,
            string? templateDatabase,
            ParsedSql parsed,
            bool confirmInferredTypes,
            FieldsCsvImportOptions? fieldsCsvOptions,
            RbFieldsMetadataLookup? rbFieldsLookup,
            bool isMetadataSql,
            Func<string, List<Models.MissingColumnInfo>, bool, Task<Models.MissingColumnDialogResult>> missingColumnsPromptCallback,
            CancellationToken cancellationToken)
        {
            var skippedColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(safeTemplateDb))
            {
                try
                {
                    string copyStructSql = $"SELECT * INTO [{safeTargetDb}].[dbo].[{parsed.TableName}] FROM [{safeTemplateDb}].[dbo].[{parsed.TableName}] WHERE 1=0";
                    await targetConn.ExecuteAsync(new CommandDefinition(copyStructSql, cancellationToken: cancellationToken)).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("Failed to copy structure for {TableName}: {ErrorMessage}", parsed.TableName, ex.Message);
                    throw new Exception($"Could not copy the required structure for table {parsed.TableName} from template database. Ensure the table exists in {templateDatabase}.");
                }
            }
            else if (isMetadataSql)
            {
                var inferred = SqlImportSchemaInferrer.InferColumns(parsed.Statements, cancellationToken);
                var columnsToCreate = new List<(string Name, string SqlType)>(inferred.Count);
                foreach (var col in inferred)
                {
                    string sqlType = col.Name.ToUpperInvariant() switch
                    {
                        "F1451" or "F1452" or "F1453" or "F1458" => "NVARCHAR(255)",
                        "F1454" => "NVARCHAR(MAX)",
                        _ => col.ToSqlType()
                    };
                    columnsToCreate.Add((col.Name, sqlType));
                }

                try
                {
                    string createTableSql = SqlImportSchemaInferrer.BuildCreateTableSql(parsed.TableName, columnsToCreate);
                    await targetConn.ExecuteAsync(new CommandDefinition(createTableSql, cancellationToken: cancellationToken)).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("Failed to create metadata table structure for {TableName}: {ErrorMessage}", parsed.TableName, ex.Message);
                    throw new Exception($"Could not create structure for metadata table {parsed.TableName}: {ex.Message}", ex);
                }
            }
            else if (fieldsCsvOptions != null)
            {
                var inferred = SqlImportSchemaInferrer.InferColumns(parsed.Statements, cancellationToken);
                var columnsToCreate = new List<(string Name, string SqlType)>();
                var missingFromDict = new List<(string Name, string SuggestedType)>();

                int resolvedCount = 0;
                foreach (var col in inferred)
                {
                    if (fieldsCsvOptions.Entries.TryGetValue(col.Name, out var dictEntry))
                    {
                        columnsToCreate.Add((col.Name, FieldDictionarySqlTypeMapper.MapToSqlType(dictEntry)));
                        resolvedCount++;
                    }
                    else
                    {
                        string fallbackType = col.ToSqlType();
                        missingFromDict.Add((col.Name, fallbackType));
                        columnsToCreate.Add((col.Name, fallbackType));
                    }
                }

                _logger.LogInfo(
                    "Schema validation for {TableName} against Fields.csv: {ResolvedCount} resolved, {MissingCount} missing ({MissingColumns})",
                    parsed.TableName,
                    resolvedCount,
                    missingFromDict.Count,
                    missingFromDict.Count > 0 ? string.Join(", ", missingFromDict.Select(m => m.Name)) : "none");

                // Only prompt if one or more columns are missing from Fields.csv and had to be inferred
                if (missingFromDict.Count > 0)
                {
                    var promptCols = missingFromDict.Select(c => new Models.MissingColumnInfo
                    {
                        ColumnName = c.Name,
                        Description = ResolveFieldDescription(parsed.TableName, c.Name, fieldsCsvOptions, rbFieldsLookup),
                        IsInSource = true,
                        IsInTarget = false,
                        ShouldImport = true,
                        SuggestedDataType = c.SuggestedType
                    }).ToList();

                    var dialogResult = await missingColumnsPromptCallback(parsed.TableName, promptCols, true).ConfigureAwait(false);
                    if (dialogResult.Action == Models.MissingColumnAction.Cancel)
                    {
                        _logger.LogWarning("User cancelled import during missing dictionary column confirmation for {TableName}.", parsed.TableName);
                        throw new OperationCanceledException("Import cancelled by user during column type confirmation.", cancellationToken);
                    }

                    var resolvedMissing = dialogResult.Columns.ToDictionary(c => c.ColumnName, StringComparer.OrdinalIgnoreCase);
                    var finalCols = new List<(string Name, string SqlType)>();
                    foreach (var col in columnsToCreate)
                    {
                        if (resolvedMissing.TryGetValue(col.Name, out var userCol))
                        {
                            if (userCol.ShouldImport)
                            {
                                finalCols.Add((col.Name, userCol.SuggestedDataType));
                            }
                            else
                            {
                                skippedColumns.Add(col.Name);
                            }
                        }
                        else
                        {
                            finalCols.Add(col);
                        }
                    }
                    columnsToCreate = finalCols;
                }

                try
                {
                    string createTableSql = SqlImportSchemaInferrer.BuildCreateTableSql(parsed.TableName, columnsToCreate);
                    await targetConn.ExecuteAsync(new CommandDefinition(createTableSql, cancellationToken: cancellationToken)).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("Failed to create structure from Fields.csv for {TableName}: {ErrorMessage}", parsed.TableName, ex.Message);
                    throw new Exception($"Could not create structure for table {parsed.TableName} from Fields.csv: {ex.Message}", ex);
                }
            }
            else if (rbFieldsLookup != null && rbFieldsLookup.HasEntries)
            {
                var inferred = SqlImportSchemaInferrer.InferColumns(parsed.Statements, cancellationToken);
                var columnsToCreate = new List<(string Name, string SqlType)>();
                var missingFromDict = new List<(string Name, string SuggestedType)>();

                int resolvedCount = 0;
                foreach (var col in inferred)
                {
                    if (rbFieldsLookup.TryGetType(parsed.TableName, col.Name, out string rbType))
                    {
                        columnsToCreate.Add((col.Name, FieldDictionarySqlTypeMapper.MapRbFieldTypeToSqlType(rbType, col.Type)));
                        resolvedCount++;
                    }
                    else
                    {
                        string fallbackType = col.ToSqlType();
                        missingFromDict.Add((col.Name, fallbackType));
                        columnsToCreate.Add((col.Name, fallbackType));
                    }
                }

                _logger.LogInfo(
                    "Schema validation for {TableName} against RB_FIELDS: {ResolvedCount} resolved, {MissingCount} missing ({MissingColumns})",
                    parsed.TableName,
                    resolvedCount,
                    missingFromDict.Count,
                    missingFromDict.Count > 0 ? string.Join(", ", missingFromDict.Select(m => m.Name)) : "none");

                if (missingFromDict.Count > 0)
                {
                    var promptCols = missingFromDict.Select(c => new Models.MissingColumnInfo
                    {
                        ColumnName = c.Name,
                        Description = ResolveFieldDescription(parsed.TableName, c.Name, fieldsCsvOptions, rbFieldsLookup),
                        IsInSource = true,
                        IsInTarget = false,
                        ShouldImport = true,
                        SuggestedDataType = c.SuggestedType
                    }).ToList();

                    var dialogResult = await missingColumnsPromptCallback(parsed.TableName, promptCols, true).ConfigureAwait(false);
                    if (dialogResult.Action == Models.MissingColumnAction.Cancel)
                    {
                        _logger.LogWarning("User cancelled import during missing RB_FIELDS column confirmation for {TableName}.", parsed.TableName);
                        throw new OperationCanceledException("Import cancelled by user during column type confirmation.", cancellationToken);
                    }

                    var resolvedMissing = dialogResult.Columns.ToDictionary(c => c.ColumnName, StringComparer.OrdinalIgnoreCase);
                    var finalCols = new List<(string Name, string SqlType)>();
                    foreach (var col in columnsToCreate)
                    {
                        if (resolvedMissing.TryGetValue(col.Name, out var userCol))
                        {
                            if (userCol.ShouldImport)
                            {
                                finalCols.Add((col.Name, userCol.SuggestedDataType));
                            }
                            else
                            {
                                skippedColumns.Add(col.Name);
                            }
                        }
                        else
                        {
                            finalCols.Add(col);
                        }
                    }
                    columnsToCreate = finalCols;
                }

                try
                {
                    string createTableSql = SqlImportSchemaInferrer.BuildCreateTableSql(parsed.TableName, columnsToCreate);
                    await targetConn.ExecuteAsync(new CommandDefinition(createTableSql, cancellationToken: cancellationToken)).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("Failed to create structure from RB_FIELDS for {TableName}: {ErrorMessage}", parsed.TableName, ex.Message);
                    throw new Exception($"Could not create structure for table {parsed.TableName} from RB_FIELDS: {ex.Message}", ex);
                }
            }
            else
            {
                var inferred = SqlImportSchemaInferrer.InferColumns(parsed.Statements, cancellationToken);
                List<(string Name, string SqlType)> columnsToCreate;

                if (confirmInferredTypes && inferred.Count > 0)
                {
                    var promptCols = inferred.Select(c => new Models.MissingColumnInfo
                    {
                        ColumnName = c.Name,
                        Description = ResolveFieldDescription(parsed.TableName, c.Name, fieldsCsvOptions, rbFieldsLookup),
                        IsInSource = true,
                        IsInTarget = false,
                        ShouldImport = true,
                        SuggestedDataType = c.ToSqlType()
                    }).ToList();

                    var dialogResult = await missingColumnsPromptCallback(parsed.TableName, promptCols, true).ConfigureAwait(false);
                    if (dialogResult.Action == Models.MissingColumnAction.Cancel)
                    {
                        _logger.LogWarning("User cancelled import during Confirm Column Data Types dialog for {TableName}.", parsed.TableName);
                        throw new OperationCanceledException("Import cancelled by user during column type confirmation.", cancellationToken);
                    }

                    columnsToCreate = new List<(string Name, string SqlType)>();
                    foreach (var col in dialogResult.Columns)
                    {
                        if (col.ShouldImport)
                        {
                            columnsToCreate.Add((col.ColumnName, col.SuggestedDataType));
                        }
                        else
                        {
                            skippedColumns.Add(col.ColumnName);
                        }
                    }
                }
                else
                {
                    columnsToCreate = inferred.Select(c => (c.Name, c.ToSqlType())).ToList();
                }

                try
                {
                    string createTableSql = SqlImportSchemaInferrer.BuildCreateTableSql(parsed.TableName, columnsToCreate);
                    await targetConn.ExecuteAsync(new CommandDefinition(createTableSql, cancellationToken: cancellationToken)).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("Failed to infer and create structure for {TableName}: {ErrorMessage}", parsed.TableName, ex.Message);
                    throw new Exception($"Could not create structure for table {parsed.TableName} without a template database: {ex.Message}", ex);
                }
            }

            return skippedColumns;
        }

        private async Task<HashSet<string>> ValidateAndResolveVersionMismatchesAsync(
            SqlConnection targetConn,
            ParsedSql parsed,
            FieldsCsvImportOptions? fieldsCsvOptions,
            RbFieldsMetadataLookup? rbFieldsLookup,
            Func<string, List<Models.MissingColumnInfo>, bool, Task<Models.MissingColumnDialogResult>> missingColumnsPromptCallback,
            CancellationToken cancellationToken)
        {
            var skippedColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sourceColumns = SqlImportSchemaInferrer.InferColumns(parsed.Statements, cancellationToken);
            if (sourceColumns.Count == 0)
            {
                return skippedColumns;
            }

            const string colMetaSql = @"
                SELECT
                    c.name AS ColumnName,
                    c.is_nullable AS IsNullable,
                    TYPE_NAME(c.user_type_id) AS TypeName,
                    c.max_length AS MaxLength,
                    c.precision AS Precision,
                    c.scale AS Scale,
                    CASE WHEN dc.object_id IS NOT NULL THEN 1 ELSE 0 END AS HasDefault
                FROM sys.columns c
                LEFT JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
                WHERE c.object_id = OBJECT_ID(@TableName)";

            var targetCols = (await targetConn.QueryAsync(
                new CommandDefinition(colMetaSql, new { TableName = $"dbo.{parsed.TableName}" }, cancellationToken: cancellationToken)).ConfigureAwait(false)).ToList();

            if (targetCols.Count == 0)
            {
                return skippedColumns;
            }

            var targetColMap = new Dictionary<string, dynamic>(StringComparer.OrdinalIgnoreCase);
            foreach (var tc in targetCols)
            {
                string colName = (string)tc.ColumnName;
                targetColMap[colName] = tc;
            }

            var sourceColNames = new HashSet<string>(sourceColumns.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);
            var mismatches = new List<Models.MissingColumnInfo>();

            foreach (var srcCol in sourceColumns)
            {
                if (!targetColMap.ContainsKey(srcCol.Name))
                {
                    mismatches.Add(new Models.MissingColumnInfo
                    {
                        ColumnName = srcCol.Name,
                        Description = ResolveFieldDescription(parsed.TableName, srcCol.Name, fieldsCsvOptions, rbFieldsLookup),
                        IsInSource = true,
                        IsInTarget = false,
                        ShouldImport = true,
                        SuggestedDataType = srcCol.ToSqlType()
                    });
                }
            }

            foreach (var tc in targetCols)
            {
                string colName = (string)tc.ColumnName;
                if (!sourceColNames.Contains(colName))
                {
                    mismatches.Add(new Models.MissingColumnInfo
                    {
                        ColumnName = colName,
                        Description = ResolveFieldDescription(parsed.TableName, colName, fieldsCsvOptions, rbFieldsLookup),
                        IsInSource = false,
                        IsInTarget = true,
                        ShouldImport = false
                    });
                }
            }

            if (mismatches.Count == 0)
            {
                return skippedColumns;
            }

            int extraInSource = mismatches.Count(m => m.IsInSource && !m.IsInTarget);
            int missingFromSource = mismatches.Count(m => !m.IsInSource && m.IsInTarget);
            _logger.LogInfo(
                "Column mismatch check for {TableName}: {ExtraInSourceCount} extra in source, {MissingFromSourceCount} missing from source",
                parsed.TableName, extraInSource, missingFromSource);

            var dialogResult = await missingColumnsPromptCallback(parsed.TableName, mismatches, false).ConfigureAwait(false);
            if (dialogResult.Action == Models.MissingColumnAction.Cancel)
            {
                _logger.LogWarning("User cancelled import during proactive Missing Columns dialog for {TableName}.", parsed.TableName);
                throw new OperationCanceledException("Import cancelled by user due to column mismatches.", cancellationToken);
            }

            string safeTable = parsed.TableName.Replace("]", "]]");
            foreach (var col in dialogResult.Columns)
            {
                if (col.IsInSource && !col.IsInTarget)
                {
                    if (col.ShouldImport)
                    {
                        string sqlType = string.IsNullOrWhiteSpace(col.SuggestedDataType) ? "NVARCHAR(MAX)" : col.SuggestedDataType.Trim();
                        string safeCol = col.ColumnName.Replace("]", "]]");
                        string addColSql = $"ALTER TABLE [dbo].[{safeTable}] ADD [{safeCol}] {sqlType} NULL";
                        await targetConn.ExecuteAsync(new CommandDefinition(addColSql, cancellationToken: cancellationToken)).ConfigureAwait(false);
                    }
                    else
                    {
                        skippedColumns.Add(col.ColumnName);
                    }
                }
                else if (!col.IsInSource && col.IsInTarget && targetColMap.TryGetValue(col.ColumnName, out var tc))
                {
                    bool isNullable = (bool)tc.IsNullable;
                    int hasDefault = (int)tc.HasDefault;
                    if (!isNullable && hasDefault == 0)
                    {
                        string typeDecl = FormatSqlTypeDeclaration((string)tc.TypeName, (short)tc.MaxLength, (byte)tc.Precision, (byte)tc.Scale);
                        string safeCol = col.ColumnName.Replace("]", "]]");
                        string alterNullSql = $"ALTER TABLE [dbo].[{safeTable}] ALTER COLUMN [{safeCol}] {typeDecl} NULL";
                        await targetConn.ExecuteAsync(new CommandDefinition(alterNullSql, cancellationToken: cancellationToken)).ConfigureAwait(false);
                    }
                }
            }

            return skippedColumns;
        }

        private static string FormatSqlTypeDeclaration(string typeName, short maxLength, byte precision, byte scale)
        {
            string lower = typeName.ToLowerInvariant();
            if (lower == "varchar" || lower == "char" || lower == "varbinary" || lower == "binary")
            {
                return maxLength == -1 ? $"{typeName}(MAX)" : $"{typeName}({maxLength})";
            }
            if (lower == "nvarchar" || lower == "nchar")
            {
                return maxLength == -1 ? $"{typeName}(MAX)" : $"{typeName}({maxLength / 2})";
            }
            if (lower == "decimal" || lower == "numeric")
            {
                return $"{typeName}({precision}, {scale})";
            }
            return typeName;
        }

        private static string FilterSkippedColumnsFromCreateView(string stmt, HashSet<string> skippedColumns)
        {
            var viewMatch = CreateViewFilterRegex.Match(stmt);

            if (!viewMatch.Success) return stmt;

            var keptCols = viewMatch.Groups["cols"].Value
                .Split(',')
                .Select(c => c.Trim())
                .Where(c => !skippedColumns.Contains(c.Trim('[', ']', '"', '\'')));

            return $"{viewMatch.Groups["prefix"].Value}{string.Join(", ", keptCols)}{viewMatch.Groups["suffix"].Value}";
        }

        internal sealed class ParsedSql
        {
            public string TableName { get; set; } = "";
            public List<string> Statements { get; set; } = new List<string>();
        }

        internal sealed record SqlStatementBatch(
            bool IsBatchedInserts,
            List<string> Statements,
            string CombinedSql);

        internal static List<SqlStatementBatch> GroupStatementsIntoBatches(
            IEnumerable<string> statements,
            int maxStatementsPerBatch = 250,
            int maxCharsPerBatch = 256 * 1024)
        {
            var batches = new List<SqlStatementBatch>();
            var pendingInserts = new List<string>();
            int pendingChars = 0;

            void FlushPendingInserts()
            {
                if (pendingInserts.Count == 0) return;

                var batchStmts = new List<string>(pendingInserts);
                string combined = batchStmts.Count == 1
                    ? batchStmts[0]
                    : string.Join(";\n", batchStmts);
                batches.Add(new SqlStatementBatch(true, batchStmts, combined));
                pendingInserts.Clear();
                pendingChars = 0;
            }

            foreach (var raw in statements)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;

                string stmt = raw.Trim();
                if (IsInsertStatement(stmt))
                {
                    int addedLength = stmt.Length + (pendingInserts.Count > 0 ? 2 : 0);
                    if (pendingInserts.Count > 0 &&
                        (pendingInserts.Count >= maxStatementsPerBatch || pendingChars + addedLength > maxCharsPerBatch))
                    {
                        FlushPendingInserts();
                    }

                    pendingInserts.Add(stmt);
                    pendingChars += stmt.Length + (pendingInserts.Count > 1 ? 2 : 0);
                }
                else
                {
                    FlushPendingInserts();
                    batches.Add(new SqlStatementBatch(false, new List<string> { stmt }, stmt));
                }
            }

            FlushPendingInserts();
            return batches;
        }

        internal static ParsedSql ParseSqlImportFile(string content, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = new ParsedSql();

            // Extract @CREATE(TableName,...)
            var createMatch = CreateMacroRegex.Match(content);
            if (createMatch.Success)
            {
                result.TableName = createMatch.Groups[1].Value.Trim();
            }

            // Extract CREATE VIEW ... AS SELECT ... FROM ... to find the temporary view name
            string viewName = "";
            var viewMatch = CreateViewNameRegex.Match(content);
            if (viewMatch.Success)
            {
                viewName = viewMatch.Groups[1].Value.Trim();
            }

            // Split content into statements safely (respecting string literals)
            var rawStatements = SplitSqlStatements(content, cancellationToken);

            int stmtIndex = 0;
            foreach (var stmt in rawStatements)
            {
                if ((stmtIndex++ & 1023) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                // Skip macro statements
                if (stmt.StartsWith("@", StringComparison.OrdinalIgnoreCase)) continue;

                string processedStmt = stmt;

                // If this is an INSERT statement, fix empty commas, expand date macros, and split >500-row VALUES lists
                if (IsInsertStatement(processedStmt))
                {
                    processedStmt = FixEmptySqlValues(processedStmt);
                    processedStmt = ProcessDateMacros(processedStmt);
                    result.Statements.AddRange(SplitMultiRowInsert(processedStmt, maxRowsPerInsert: 50, cancellationToken: cancellationToken));
                    continue;
                }

                // If it's dropping the view but using DROP TABLE, fix it to DROP VIEW
                if (!string.IsNullOrEmpty(viewName) && processedStmt.StartsWith($"DROP TABLE {viewName}", StringComparison.OrdinalIgnoreCase))
                {
                    processedStmt = $"DROP VIEW {viewName}";
                }

                result.Statements.Add(processedStmt);
            }

            return result;
        }

        internal static List<string> SplitMultiRowInsert(
            string stmt,
            int maxRowsPerInsert = 50,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(stmt) || maxRowsPerInsert <= 0)
            {
                return new List<string> { stmt };
            }

            int valuesIdx = FindTopLevelValuesKeywordIndex(stmt);
            if (valuesIdx < 0)
            {
                return new List<string> { stmt };
            }

            var tuples = new List<string>();
            bool inString = false;
            bool inBlockComment = false;
            int parenDepth = 0;
            int tupleStart = -1;
            bool expectingTupleAfterComma = false;

            for (int i = valuesIdx + 6; i < stmt.Length; i++)
            {
                if ((i & 0xFFFF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                char c = stmt[i];

                if (inString)
                {
                    if (c == '\'')
                    {
                        inString = false;
                    }
                    continue;
                }

                if (inBlockComment)
                {
                    if (c == '*' && i + 1 < stmt.Length && stmt[i + 1] == '/')
                    {
                        inBlockComment = false;
                        i++;
                    }
                    continue;
                }

                if (parenDepth == 0)
                {
                    if (c == '-' && i + 1 < stmt.Length && stmt[i + 1] == '-')
                    {
                        while (i + 1 < stmt.Length && stmt[i + 1] != '\n') i++;
                        continue;
                    }

                    if (c == '/' && i + 1 < stmt.Length && stmt[i + 1] == '*')
                    {
                        inBlockComment = true;
                        i++;
                        continue;
                    }

                    if (char.IsWhiteSpace(c))
                    {
                        continue;
                    }

                    if (c == '(')
                    {
                        parenDepth = 1;
                        tupleStart = i;
                        expectingTupleAfterComma = false;
                        continue;
                    }

                    if (c == ',' && tuples.Count > 0 && !expectingTupleAfterComma)
                    {
                        expectingTupleAfterComma = true;
                        continue;
                    }

                    // Unexpected token outside row tuples (e.g. OUTPUT, ON, JOIN) - preserve original SQL untouched
                    return new List<string> { stmt };
                }
                else
                {
                    if (c == '\'')
                    {
                        inString = true;
                    }
                    else if (c == '(')
                    {
                        parenDepth++;
                    }
                    else if (c == ')')
                    {
                        parenDepth--;
                        if (parenDepth == 0 && tupleStart >= 0)
                        {
                            tuples.Add(stmt.Substring(tupleStart, i - tupleStart + 1));
                            tupleStart = -1;
                        }
                    }
                }
            }

            if (inString || inBlockComment || parenDepth != 0 || expectingTupleAfterComma || tuples.Count <= maxRowsPerInsert)
            {
                return new List<string> { stmt };
            }

            string prefix = stmt.Substring(0, valuesIdx + 6).TrimEnd();
            var chunks = new List<string>((tuples.Count + maxRowsPerInsert - 1) / maxRowsPerInsert);
            for (int offset = 0; offset < tuples.Count; offset += maxRowsPerInsert)
            {
                int count = Math.Min(maxRowsPerInsert, tuples.Count - offset);
                var sb = new StringBuilder(prefix.Length + count * 64);
                sb.Append(prefix).Append('\n');
                for (int j = 0; j < count; j++)
                {
                    if (j > 0) sb.Append(",\n");
                    sb.Append(tuples[offset + j]);
                }
                chunks.Add(sb.ToString());
            }

            return chunks;
        }

        private static int FindTopLevelValuesKeywordIndex(string stmt)
        {
            bool inString = false;
            bool inBracket = false;
            bool inQuoteIdent = false;
            bool inBlockComment = false;

            for (int i = 0; i <= stmt.Length - 6; i++)
            {
                char c = stmt[i];

                if (inString)
                {
                    if (c == '\'') inString = false;
                    continue;
                }

                if (inBlockComment)
                {
                    if (c == '*' && i + 1 < stmt.Length && stmt[i + 1] == '/')
                    {
                        inBlockComment = false;
                        i++;
                    }
                    continue;
                }

                if (inBracket)
                {
                    if (c == ']') inBracket = false;
                    continue;
                }

                if (inQuoteIdent)
                {
                    if (c == '"') inQuoteIdent = false;
                    continue;
                }

                if (c == '\'') { inString = true; continue; }
                if (c == '[') { inBracket = true; continue; }
                if (c == '"') { inQuoteIdent = true; continue; }

                if (c == '-' && i + 1 < stmt.Length && stmt[i + 1] == '-')
                {
                    while (i + 1 < stmt.Length && stmt[i + 1] != '\n') i++;
                    continue;
                }

                if (c == '/' && i + 1 < stmt.Length && stmt[i + 1] == '*')
                {
                    inBlockComment = true;
                    i++;
                    continue;
                }

                if (char.ToUpperInvariant(c) == 'V' &&
                    char.ToUpperInvariant(stmt[i + 1]) == 'A' &&
                    char.ToUpperInvariant(stmt[i + 2]) == 'L' &&
                    char.ToUpperInvariant(stmt[i + 3]) == 'U' &&
                    char.ToUpperInvariant(stmt[i + 4]) == 'E' &&
                    char.ToUpperInvariant(stmt[i + 5]) == 'S' &&
                    (i == 0 || !char.IsLetterOrDigit(stmt[i - 1])) &&
                    (i + 6 == stmt.Length || !char.IsLetterOrDigit(stmt[i + 6])))
                {
                    return i;
                }
            }

            return -1;
        }

        internal static string ProcessJulianDatesInInsert(string stmt, List<bool> isDateColumn)
        {
            if (isDateColumn == null || isDateColumn.Count == 0 || !isDateColumn.Any(b => b))
            {
                return stmt;
            }

            bool inString = false;
            bool inBracketIdentifier = false;
            bool inQuoteIdentifier = false;
            bool inValuesClause = false;
            bool inValuesRow = false;

            var currentVal = new StringBuilder();
            int colIndex = 0;
            var newStmt = new StringBuilder(stmt.Length);

            for (int i = 0; i < stmt.Length; i++)
            {
                char c = stmt[i];

                if (c == '\'' && !inBracketIdentifier && !inQuoteIdentifier)
                {
                    inString = !inString;
                    if (inValuesRow) currentVal.Append(c);
                    else newStmt.Append(c);
                }
                else if (!inString)
                {
                    bool wasBracketOrQuote = false;
                    if (c == '[' && !inQuoteIdentifier)
                    {
                        inBracketIdentifier = true;
                        wasBracketOrQuote = true;
                        if (inValuesRow) currentVal.Append(c);
                        else newStmt.Append(c);
                    }
                    else if (c == ']' && inBracketIdentifier)
                    {
                        inBracketIdentifier = false;
                        wasBracketOrQuote = true;
                        if (inValuesRow) currentVal.Append(c);
                        else newStmt.Append(c);
                    }
                    else if (c == '\"' && !inBracketIdentifier)
                    {
                        inQuoteIdentifier = !inQuoteIdentifier;
                        wasBracketOrQuote = true;
                        if (inValuesRow) currentVal.Append(c);
                        else newStmt.Append(c);
                    }

                    if (!wasBracketOrQuote)
                    {
                        if (!inBracketIdentifier && !inQuoteIdentifier)
                        {
                            // Check for VALUES keyword
                            if (!inValuesClause && i + 5 < stmt.Length &&
                                char.ToUpperInvariant(c) == 'V' &&
                                char.ToUpperInvariant(stmt[i + 1]) == 'A' &&
                                char.ToUpperInvariant(stmt[i + 2]) == 'L' &&
                                char.ToUpperInvariant(stmt[i + 3]) == 'U' &&
                                char.ToUpperInvariant(stmt[i + 4]) == 'E' &&
                                char.ToUpperInvariant(stmt[i + 5]) == 'S' &&
                                (i == 0 || !char.IsLetterOrDigit(stmt[i - 1])) &&
                                (i + 6 == stmt.Length || !char.IsLetterOrDigit(stmt[i + 6])))
                            {
                                inValuesClause = true;
                            }

                            if (inValuesClause)
                            {
                                if (c == '(' && !inValuesRow)
                                {
                                    inValuesRow = true;
                                    colIndex = 0;
                                    newStmt.Append(c);
                                    currentVal.Clear();
                                }
                                else if (c == ')' && inValuesRow)
                                {
                                    inValuesRow = false;
                                    string valStr = currentVal.ToString();
                                    string processed = ProcessSingleJulianValue(valStr.Trim(), colIndex, isDateColumn);
                                    newStmt.Append(processed).Append(c);
                                    currentVal.Clear();
                                }
                                else if (c == ',' && inValuesRow)
                                {
                                    string valStr = currentVal.ToString();
                                    string processed = ProcessSingleJulianValue(valStr.Trim(), colIndex, isDateColumn);
                                    newStmt.Append(processed).Append(c);
                                    currentVal.Clear();
                                    colIndex++;
                                }
                                else
                                {
                                    if (inValuesRow) currentVal.Append(c);
                                    else newStmt.Append(c);
                                }
                            }
                            else
                            {
                                newStmt.Append(c);
                            }
                        }
                        else
                        {
                            if (inValuesRow) currentVal.Append(c);
                            else newStmt.Append(c);
                        }
                    }
                }
                else
                {
                    if (inValuesRow) currentVal.Append(c);
                    else newStmt.Append(c);
                }
            }

            return newStmt.ToString();
        }

        private static string ProcessSingleJulianValue(string valStr, int colIndex, List<bool> isDateColumn)
        {
            if (colIndex < isDateColumn.Count && isDateColumn[colIndex])
            {
                var jMatch = JulianDateLiteralRegex.Match(valStr);
                if (jMatch.Success)
                {
                    string yearStr = jMatch.Groups[1].Value;
                    string dayStr = jMatch.Groups[2].Value;
                    string timeStr = jMatch.Groups[3].Value;

                    if (int.TryParse(yearStr, out int year) && year >= 1753 && year <= 9999 &&
                        int.TryParse(dayStr, out int day) && day >= 1 && day <= (DateTime.IsLeapYear(year) ? 366 : 365))
                    {
                        try
                        {
                            DateTime dt = new DateTime(year, 1, 1).AddDays(day - 1);
                            if (!string.IsNullOrEmpty(timeStr))
                            {
                                return $"'{dt.ToString("yyyy-MM-dd")} {timeStr}'";
                            }
                            else
                            {
                                return $"'{dt.ToString("yyyy-MM-dd")}'";
                            }
                        }
                        catch { }
                    }
                }
            }
            return valStr;
        }

        internal static string ProcessDateMacros(string statement)
        {
            if (string.IsNullOrEmpty(statement) ||
                statement.IndexOf("@DS", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return statement;
            }

            return DateMacroRegex.Replace(statement, match =>
            {
                string macro = match.Groups[1].Value.ToUpperInvariant();
                string timePart = match.Groups[2].Value;

                string sqlExpression;

                if (macro == "@DSSF")
                {
                    sqlExpression = "CONVERT(VARCHAR(10), GETDATE(), 120)";
                }
                else if (macro.StartsWith("@DSS+") || macro.StartsWith("@DSS-"))
                {
                    string sign = macro.Substring(4, 1); // get the +/-
                    string days = macro.Substring(5); // get the numbers
                    sqlExpression = $"CONVERT(VARCHAR(10), DATEADD(day, {sign}{days}, GETDATE()), 120)";
                }
                else if (macro == "@DSWD")
                {
                    // Start of week (Sunday)
                    sqlExpression = "CONVERT(VARCHAR(10), DATEADD(day, 1 - DATEPART(weekday, GETDATE()), GETDATE()), 120)";
                }
                else if (macro == "@DSWF")
                {
                    // End of week (Saturday)
                    sqlExpression = "CONVERT(VARCHAR(10), DATEADD(day, 7 - DATEPART(weekday, GETDATE()), GETDATE()), 120)";
                }
                else if (macro.StartsWith("@DSW+") || macro.StartsWith("@DSW-"))
                {
                    string sign = macro.Substring(4, 1);
                    string days = macro.Substring(5);
                    sqlExpression = $"CONVERT(VARCHAR(10), DATEADD(day, {sign}{days} + (1 - DATEPART(weekday, GETDATE())), GETDATE()), 120)";
                }
                else
                {
                    return match.Value; // Return original if unknown macro
                }

                if (!string.IsNullOrEmpty(timePart))
                {
                    // If there was a time part, append it
                    return $"CONVERT(DATETIME, {sqlExpression} + ' {timePart}', 120)";
                }

                return sqlExpression;
            });
        }

        internal static List<string> SplitSqlStatements(string sql, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var statements = new List<string>();
            bool inString = false;
            var sb = new StringBuilder();

            for (int i = 0; i < sql.Length; i++)
            {
                if ((i & 0xFFFF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                char c = sql[i];

                if (c == '\'')
                {
                    // If we encounter a quote, it toggles the string state, UNLESS it's escaped (two quotes)
                    // We just toggle it. If it's escaped, the next quote will toggle it back immediately.
                    inString = !inString;
                    sb.Append(c);
                }
                else if (c == ';' && !inString)
                {
                    string stmt = sb.ToString().Trim();
                    if (!string.IsNullOrEmpty(stmt))
                    {
                        statements.Add(stmt);
                    }
                    sb.Clear();
                }
                else
                {
                    sb.Append(c);
                }
            }

            if (sb.Length > 0)
            {
                string stmt = sb.ToString().Trim();
                if (!string.IsNullOrEmpty(stmt))
                {
                    statements.Add(stmt);
                }
            }

            return statements;
        }

        internal static string FixEmptySqlValues(string statement)
        {
            var sb = new StringBuilder(statement.Length);
            bool inString = false;
            bool inBracketIdentifier = false;
            bool inQuoteIdentifier = false;
            bool inValuesClause = false;
            char prevChar = '\0';

            for (int i = 0; i < statement.Length; i++)
            {
                char c = statement[i];

                // Handle single-quoted strings
                if (c == '\'' && !inBracketIdentifier && !inQuoteIdentifier)
                {
                    inString = !inString;
                    sb.Append(c);
                }
                else if (!inString)
                {
                    bool wasBracketOrQuote = false;

                    // Handle bracketed identifiers [Col, Name]
                    if (c == '[' && !inQuoteIdentifier)
                    {
                        inBracketIdentifier = true;
                        wasBracketOrQuote = true;
                        sb.Append(c);
                    }
                    else if (c == ']' && inBracketIdentifier)
                    {
                        inBracketIdentifier = false;
                        wasBracketOrQuote = true;
                        sb.Append(c);
                    }
                    // Handle quoted identifiers "Col, Name"
                    else if (c == '\"' && !inBracketIdentifier)
                    {
                        inQuoteIdentifier = !inQuoteIdentifier;
                        wasBracketOrQuote = true;
                        sb.Append(c);
                    }

                    if (!wasBracketOrQuote)
                    {
                        if (!inBracketIdentifier && !inQuoteIdentifier)
                        {
                            // Check for VALUES keyword (only if not already found at top level)
                            if (!inValuesClause && i + 5 < statement.Length &&
                                char.ToUpperInvariant(c) == 'V' &&
                                char.ToUpperInvariant(statement[i + 1]) == 'A' &&
                                char.ToUpperInvariant(statement[i + 2]) == 'L' &&
                                char.ToUpperInvariant(statement[i + 3]) == 'U' &&
                                char.ToUpperInvariant(statement[i + 4]) == 'E' &&
                                char.ToUpperInvariant(statement[i + 5]) == 'S' &&
                                (i == 0 || !char.IsLetterOrDigit(statement[i - 1])) &&
                                (i + 6 == statement.Length || !char.IsLetterOrDigit(statement[i + 6])))
                            {
                                inValuesClause = true;
                            }

                            if (inValuesClause)
                            {
                                if (c == ',' && prevChar == ',')
                                {
                                    sb.Append("NULL,");
                                }
                                else if (c == ',' && prevChar == '(')
                                {
                                    sb.Append("NULL,");
                                }
                                else if (c == ')' && prevChar == ',')
                                {
                                    sb.Append("NULL)");
                                }
                                else
                                {
                                    sb.Append(c);
                                }
                            }
                            else
                            {
                                sb.Append(c);
                            }
                        }
                        else
                        {
                            sb.Append(c);
                        }
                    }
                }
                else
                {
                    sb.Append(c);
                }

                // Skip spaces when tracking the previous structural character
                if (!char.IsWhiteSpace(c))
                {
                    prevChar = c;
                }
            }

            return sb.ToString();
        }

        internal static bool IsInsertStatement(string stmt)
        {
            if (string.IsNullOrWhiteSpace(stmt)) return false;

            int i = 0;
            int len = stmt.Length;
            while (i < len)
            {
                if (char.IsWhiteSpace(stmt[i]))
                {
                    i++;
                    continue;
                }

                if (stmt[i] == '-' && i + 1 < len && stmt[i + 1] == '-')
                {
                    i += 2;
                    while (i < len && stmt[i] != '\n')
                    {
                        i++;
                    }
                    if (i < len && stmt[i] == '\n') i++;
                    continue;
                }

                if (stmt[i] == '/' && i + 1 < len && stmt[i + 1] == '*')
                {
                    int endIdx = stmt.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    if (endIdx < 0) return false;
                    i = endIdx + 2;
                    continue;
                }

                break;
            }

            return stmt.AsSpan(i).StartsWith("INSERT", StringComparison.OrdinalIgnoreCase);
        }

        public async Task<int> GetMatchRowIndexAsync(string server, string database, string? user, string? pass, string sql, object? parameters, string? filterClause, string searchText, Dictionary<string, string?> columnTypes, int startRowIndex, string? sortCol, string? sortDir, bool forward, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(searchText)) return -1;
            string safeFilter = searchText.Replace("'", "''");

            List<string> searchParts = new List<string>();
            foreach (var kvp in columnTypes)
            {
                string col = kvp.Key;
                string? type = kvp.Value;
                if (type != null && SafeStringTypes.Contains(type))
                {
                    searchParts.Add($"[{col}] LIKE '%{safeFilter}%'");
                }
                else
                {
                    searchParts.Add($"CAST([{col}] AS NVARCHAR(MAX)) LIKE '%{safeFilter}%'");
                }
            }
            string searchExpression = string.Join(" OR ", searchParts);

            string finalSql = ApplyFilter(sql, filterClause);

            string orderBy = "(SELECT NULL)";
            if (!string.IsNullOrEmpty(sortCol))
            {
                string safeCol = sortCol.Replace("[", "").Replace("]", "");
                if (safeCol.Equals("Field", StringComparison.OrdinalIgnoreCase))
                {
                    orderBy = $"TRY_CAST(SUBSTRING([{safeCol}], 2, LEN([{safeCol}])) AS INT) {sortDir}, [{safeCol}] {sortDir}";
                }
                else
                {
                    orderBy = $"[{safeCol}] {sortDir}";
                }
            }

            string comparison = forward ? ">" : "<";
            string orderDirection = forward ? "ASC" : "DESC";

            string query = $@"
                SELECT TOP 1 RowNum
                FROM (
                    SELECT ROW_NUMBER() OVER (ORDER BY {orderBy}) - 1 as RowNum, *
                    FROM ({finalSql}) AS _Base
                ) AS _Ordered
                WHERE RowNum {comparison} {startRowIndex}
                AND ({searchExpression})
                ORDER BY RowNum {orderDirection}";

            using (var conn = new SqlConnection(GetConnectionString(server, database, user, pass)))
            {
                await conn.OpenAsync(cancellationToken);
                var cmdDef = new CommandDefinition(query, parameters, commandTimeout: GetQueryCommandTimeout(), cancellationToken: cancellationToken);
                object? result;
                try
                {
                    result = await conn.ExecuteScalarAsync<object>(cmdDef);
                }
                catch (SqlException ex) when (ex.Number == 1033)
                {
                    string offsetFinalSql = ApplyFilter(sql, filterClause, true);
                    string offsetSql = $@"
                        SELECT TOP 1 RowNum
                        FROM (
                            SELECT ROW_NUMBER() OVER (ORDER BY {orderBy}) - 1 as RowNum, *
                            FROM ({offsetFinalSql}) AS _Base
                        ) AS _Ordered
                        WHERE RowNum {comparison} {startRowIndex}
                        AND ({searchExpression})
                        ORDER BY RowNum {orderDirection}";
                    var offsetCmdDef = new CommandDefinition(offsetSql, parameters, commandTimeout: GetQueryCommandTimeout(), cancellationToken: cancellationToken);
                    result = await conn.ExecuteScalarAsync<object>(offsetCmdDef);
                }

                if (result == null || result == DBNull.Value) return -1;
                return Convert.ToInt32(result);
            }
        }
    }
}
