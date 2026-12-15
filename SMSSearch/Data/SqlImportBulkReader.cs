using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

#nullable enable

namespace SMS_Search.Data
{
    internal sealed class BulkCopyNotEligibleException : Exception
    {
        public BulkCopyNotEligibleException(string message) : base(message)
        {
        }

        public BulkCopyNotEligibleException(string message, Exception innerException) : base(message, innerException)
        {
        }
    }

    internal sealed class BulkImportDataException : Exception
    {
        public BulkImportDataException(string message) : base(message)
        {
        }

        public BulkImportDataException(string message, Exception innerException) : base(message, innerException)
        {
        }
    }

    internal sealed record BulkValueCoercionSample(long RowNumber, string ColumnName, string RawValue, string Reason);

    internal sealed class BulkTargetColumn
    {
        public string Name { get; }
        public string SqlTypeName { get; }
        public bool IsNullable { get; }
        public bool IsDateColumn { get; }
        public Type ClrType { get; }
        public DateTime MinDate { get; }
        public DateTime MaxDate { get; }

        public BulkTargetColumn(string name, string sqlTypeName, bool isNullable = true)
        {
            Name = name;
            SqlTypeName = sqlTypeName ?? "";
            IsNullable = isNullable;
            IsDateColumn = IsDateSqlType(SqlTypeName);
            ClrType = ResolveClrType(SqlTypeName);
            (MinDate, MaxDate) = ResolveDateBounds(SqlTypeName);
        }

        private static (DateTime Min, DateTime Max) ResolveDateBounds(string sqlTypeName)
        {
            string lower = sqlTypeName.Trim().ToLowerInvariant();
            int parenIdx = lower.IndexOf('(');
            if (parenIdx >= 0)
            {
                lower = lower.Substring(0, parenIdx).Trim();
            }

            return lower switch
            {
                "datetime" => (new DateTime(1753, 1, 1), new DateTime(9999, 12, 31, 23, 59, 59, 997)),
                "smalldatetime" => (new DateTime(1900, 1, 1), new DateTime(2079, 6, 6, 23, 59, 0)),
                _ => (DateTime.MinValue, DateTime.MaxValue)
            };
        }

        public static bool IsDateSqlType(string sqlTypeName)
        {
            string lower = sqlTypeName.Trim().ToLowerInvariant();
            return lower == "datetime" ||
                   lower == "datetime2" ||
                   lower == "smalldatetime" ||
                   lower == "date" ||
                   lower == "datetimeoffset";
        }

        public static Type ResolveClrType(string sqlTypeName)
        {
            string lower = sqlTypeName.Trim().ToLowerInvariant();
            int parenIdx = lower.IndexOf('(');
            if (parenIdx >= 0)
            {
                lower = lower.Substring(0, parenIdx).Trim();
            }

            return lower switch
            {
                "bit" => typeof(bool),
                "tinyint" => typeof(byte),
                "smallint" => typeof(short),
                "int" => typeof(int),
                "bigint" => typeof(long),
                "real" => typeof(float),
                "float" => typeof(double),
                "decimal" or "numeric" or "money" or "smallmoney" => typeof(decimal),
                "datetime" or "datetime2" or "smalldatetime" or "date" => typeof(DateTime),
                "datetimeoffset" => typeof(DateTimeOffset),
                "time" => typeof(TimeSpan),
                "uniqueidentifier" => typeof(Guid),
                _ => typeof(string)
            };
        }
    }

    internal sealed class SqlImportHeaderInfo
    {
        public string? TargetTableName { get; set; }
        public string? ViewName { get; set; }
        public List<string>? ViewColumns { get; set; }
        public List<string> SampleStatements { get; } = new List<string>();
        public bool HasInserts { get; set; }
        public bool HasOnlyBulkSafeStatements { get; set; } = true;
        public string? FallbackReason { get; set; }
        public long FileSizeBytes { get; set; }
    }

    internal static class SqlImportBulkReader
    {
        private static readonly Regex CreateTableMacroRegex = new Regex(
            @"@CREATE\s*\(\s*([^,\s\)]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex CreateViewFullRegex = new Regex(
            @"CREATE\s+VIEW\s+(?:\[(?<view>[^\]]+)\]|(?<view>[^\s\(]+))\s+AS\s+SELECT\s+(?<cols>.+?)\s+FROM\s+(?:\[(?<table>[^\]]+)\]|(?<table>[^\s\;]+))",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        private static readonly Regex InsertHeaderRegex = new Regex(
            @"^INSERT\s+(?:INTO\s+)?(?:(?:\[[^\]]+\]|[^\.\s\(\[]+)\.)?(?:\[(?<table>[^\]]+)\]|(?<table>[^\s\(\[]+))(?:\s*\((?<cols>.*?)\))?\s*VALUES\b",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        private static readonly Regex DropStatementRegex = new Regex(
            @"^DROP\s+(?<kind>VIEW|TABLE)\s+(?:IF\s+EXISTS\s+)?(?:(?:\[[^\]]+\]|[^\.\s;]+)\.)?(?:\[(?<name>[^\]]+)\]|(?<name>[^\s;]+))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex DateMacroExactRegex = new Regex(
            @"^(@DSS[F\+\-]?\d*|@DSW[DF\+\-]?\d*)(?:\s+(.+))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex JulianDateUnquotedRegex = new Regex(
            @"^(\d{4})(\d{3})(?:\s+(\d{2}:\d{2}:\d{2}(?:\.\d+)?))?$",
            RegexOptions.Compiled);

        private static readonly string[] DateParseFormats = new[]
        {
            "yyyy-MM-dd",
            "yyyy-MM-dd HH:mm:ss",
            "yyyy-MM-dd HH:mm:ss.fff",
            "yyyy-MM-ddTHH:mm:ss",
            "yyyy-MM-ddTHH:mm:ss.fff",
            "yyyy-MM-dd HH:mm:ss.FFFFFFF",
            "yyyyMMdd",
            "yyyyMMdd HH:mm:ss",
            "yyyyMMdd HH:mm:ss.fff",
            "MM/dd/yyyy",
            "MM/dd/yyyy HH:mm:ss",
            "M/d/yyyy",
            "M/d/yyyy h:mm:ss tt"
        };

        public static async Task<SqlImportHeaderInfo> InspectImportFileHeaderAsync(
            string filePath,
            int maxSampleRows = 2000,
            CancellationToken cancellationToken = default)
        {
            var info = new SqlImportHeaderInfo
            {
                FileSizeBytes = new FileInfo(filePath).Length
            };

            int sampledRows = 0;
            bool stopReading = false;

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, useAsync: true);
            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 65536);

            var buffer = new char[65536];
            var stmtBuilder = new StringBuilder();
            bool inString = false;
            bool inLineComment = false;
            bool inBlockComment = false;
            bool isInsertStmt = false;
            bool inValuesClause = false;
            int valuesParenDepth = 0;

            while (!stopReading)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int charsRead = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                if (charsRead == 0)
                {
                    break;
                }

                for (int i = 0; i < charsRead; i++)
                {
                    if ((i & 0x3FFF) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    char c = buffer[i];
                    char next = (i + 1 < charsRead) ? buffer[i + 1] : '\0';

                    if (inLineComment)
                    {
                        stmtBuilder.Append(c);
                        if (c == '\n')
                        {
                            inLineComment = false;
                        }
                        continue;
                    }

                    if (inBlockComment)
                    {
                        stmtBuilder.Append(c);
                        if (c == '*' && next == '/')
                        {
                            stmtBuilder.Append('/');
                            i++;
                            inBlockComment = false;
                        }
                        continue;
                    }

                    if (inString)
                    {
                        stmtBuilder.Append(c);
                        if (c == '\'')
                        {
                            inString = false;
                        }
                        continue;
                    }

                    if (c == '\'')
                    {
                        inString = true;
                        stmtBuilder.Append(c);
                        continue;
                    }

                    if (c == '-' && next == '-')
                    {
                        inLineComment = true;
                        stmtBuilder.Append(c);
                        continue;
                    }

                    if (c == '/' && next == '*')
                    {
                        inBlockComment = true;
                        stmtBuilder.Append(c);
                        continue;
                    }

                    if (c == ';')
                    {
                        string rawStmt = stmtBuilder.ToString().Trim();
                        stmtBuilder.Clear();
                        isInsertStmt = false;
                        inValuesClause = false;
                        valuesParenDepth = 0;

                        if (!string.IsNullOrEmpty(rawStmt))
                        {
                            sampledRows += ProcessHeaderStatement(rawStmt, info);
                            if (sampledRows >= maxSampleRows)
                            {
                                stopReading = true;
                                break;
                            }
                        }
                        continue;
                    }

                    stmtBuilder.Append(c);

                    if (!isInsertStmt && stmtBuilder.Length >= 6 && stmtBuilder.Length <= 64)
                    {
                        string prefix = stmtBuilder.ToString().TrimStart();
                        if (prefix.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase) &&
                            prefix.Length > 6 && char.IsWhiteSpace(prefix[6]))
                        {
                            isInsertStmt = true;
                        }
                    }

                    if (isInsertStmt && !inValuesClause)
                    {
                        if (stmtBuilder.Length >= 12 &&
                            (c == 'S' || c == 's') &&
                            EndsWithValuesKeyword(stmtBuilder))
                        {
                            inValuesClause = true;
                            valuesParenDepth = 0;
                        }
                    }
                    else if (isInsertStmt && inValuesClause)
                    {
                        if (c == '(')
                        {
                            valuesParenDepth++;
                        }
                        else if (c == ')' && valuesParenDepth > 0)
                        {
                            valuesParenDepth--;
                            if (valuesParenDepth == 0)
                            {
                                sampledRows++;
                                if (sampledRows >= maxSampleRows)
                                {
                                    string partialInsert = stmtBuilder.ToString().Trim();
                                    stmtBuilder.Clear();
                                    if (!string.IsNullOrEmpty(partialInsert))
                                    {
                                        ProcessHeaderStatement(partialInsert, info, isTruncatedInsertSample: true);
                                    }
                                    stopReading = true;
                                    break;
                                }
                            }
                        }
                    }
                }
            }

            if (!stopReading && stmtBuilder.Length > 0)
            {
                string trailing = stmtBuilder.ToString().Trim();
                if (!string.IsNullOrEmpty(trailing))
                {
                    ProcessHeaderStatement(trailing, info);
                }
            }

            return info;
        }

        private static bool EndsWithValuesKeyword(StringBuilder sb)
        {
            int len = sb.Length;
            if (len < 7)
            {
                return false;
            }

            if (char.ToUpperInvariant(sb[len - 6]) != 'V' ||
                char.ToUpperInvariant(sb[len - 5]) != 'A' ||
                char.ToUpperInvariant(sb[len - 4]) != 'L' ||
                char.ToUpperInvariant(sb[len - 3]) != 'U' ||
                char.ToUpperInvariant(sb[len - 2]) != 'E' ||
                char.ToUpperInvariant(sb[len - 1]) != 'S')
            {
                return false;
            }

            char before = sb[len - 7];
            return !char.IsLetterOrDigit(before) && before != '_';
        }

        private static int ProcessHeaderStatement(
            string rawStmt,
            SqlImportHeaderInfo info,
            bool isTruncatedInsertSample = false)
        {
            string trimmed = StripLeadingComments(rawStmt).Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                return 0;
            }

            if (trimmed.StartsWith("@", StringComparison.Ordinal))
            {
                var createMatch = CreateTableMacroRegex.Match(trimmed);
                if (createMatch.Success && string.IsNullOrEmpty(info.TargetTableName))
                {
                    info.TargetTableName = createMatch.Groups[1].Value.Trim('[', ']', ' ');
                }
                return 0;
            }

            var viewMatch = CreateViewFullRegex.Match(trimmed);
            if (viewMatch.Success)
            {
                info.ViewName = viewMatch.Groups["view"].Value.Trim('[', ']', ' ');
                string tableName = viewMatch.Groups["table"].Value.Trim('[', ']', ' ');
                if (string.IsNullOrEmpty(info.TargetTableName))
                {
                    info.TargetTableName = tableName;
                }

                string colsRaw = viewMatch.Groups["cols"].Value.Trim();
                if (!string.IsNullOrEmpty(colsRaw) && colsRaw != "*")
                {
                    info.ViewColumns = SplitColumnList(colsRaw);
                }

                string normalized = DataRepository.ProcessDateMacros(DataRepository.FixEmptySqlValues(trimmed));
                info.SampleStatements.Add(normalized);
                return 0;
            }

            var insertMatch = InsertHeaderRegex.Match(trimmed);
            if (insertMatch.Success)
            {
                info.HasInserts = true;
                if (string.IsNullOrEmpty(info.TargetTableName))
                {
                    string insertTable = insertMatch.Groups["table"].Value.Trim('[', ']', ' ');
                    if (!string.IsNullOrEmpty(insertTable) &&
                        !string.Equals(insertTable, info.ViewName, StringComparison.OrdinalIgnoreCase))
                    {
                        info.TargetTableName = insertTable;
                    }
                }

                string normalizedInsert = DataRepository.ProcessDateMacros(DataRepository.FixEmptySqlValues(trimmed));
                info.SampleStatements.Add(normalizedInsert);
                return isTruncatedInsertSample ? 0 : 1;
            }

            var dropMatch = DropStatementRegex.Match(trimmed);
            if (dropMatch.Success)
            {
                string kind = dropMatch.Groups["kind"].Value;
                string droppedName = dropMatch.Groups["name"].Value.Trim('[', ']', ' ');
                bool isSafeViewDrop =
                    string.Equals(kind, "VIEW", StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(info.ViewName) &&
                     string.Equals(droppedName, info.ViewName, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(info.TargetTableName) &&
                     !string.Equals(droppedName, info.TargetTableName, StringComparison.OrdinalIgnoreCase) &&
                     droppedName.EndsWith("_Load", StringComparison.OrdinalIgnoreCase));

                if (!isSafeViewDrop)
                {
                    info.HasOnlyBulkSafeStatements = false;
                    info.FallbackReason ??= $"Non-view DROP TABLE '{droppedName}' requires T-SQL execution";
                }

                info.SampleStatements.Add(trimmed);
                return 0;
            }

            if (string.Equals(trimmed, "GO", StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            info.HasOnlyBulkSafeStatements = false;
            string keyword = new string(trimmed.TakeWhile(ch => !char.IsWhiteSpace(ch)).ToArray());
            info.FallbackReason ??= $"Statement '{keyword}' requires T-SQL execution";
            info.SampleStatements.Add(DataRepository.ProcessDateMacros(DataRepository.FixEmptySqlValues(trimmed)));
            return 0;
        }

        internal static List<string> SplitColumnList(string colsRaw)
        {
            var result = new List<string>();
            foreach (string part in colsRaw.Split(','))
            {
                string col = part.Trim();
                int dotIdx = col.LastIndexOf('.');
                if (dotIdx >= 0 && dotIdx + 1 < col.Length)
                {
                    col = col.Substring(dotIdx + 1).Trim();
                }

                int asIdx = col.IndexOf(" AS ", StringComparison.OrdinalIgnoreCase);
                if (asIdx >= 0)
                {
                    col = col.Substring(asIdx + 4).Trim();
                }

                col = col.Trim('[', ']', '"', ' ');
                if (!string.IsNullOrEmpty(col))
                {
                    result.Add(col);
                }
            }
            return result;
        }

        internal static string StripLeadingComments(string sql)
        {
            int i = 0;
            while (i < sql.Length)
            {
                while (i < sql.Length && char.IsWhiteSpace(sql[i]))
                {
                    i++;
                }

                if (i + 1 < sql.Length && sql[i] == '-' && sql[i + 1] == '-')
                {
                    i += 2;
                    while (i < sql.Length && sql[i] != '\n')
                    {
                        i++;
                    }
                    continue;
                }

                if (i + 1 < sql.Length && sql[i] == '/' && sql[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < sql.Length && !(sql[i] == '*' && sql[i + 1] == '/'))
                    {
                        i++;
                    }
                    i = Math.Min(sql.Length, i + 2);
                    continue;
                }

                break;
            }

            return i < sql.Length ? sql.Substring(i) : string.Empty;
        }

        internal static bool TryParseDateMacro(string rawContent, out DateTime result)
        {
            result = default;
            if (string.IsNullOrWhiteSpace(rawContent) || rawContent[0] != '@')
            {
                return false;
            }

            var match = DateMacroExactRegex.Match(rawContent.Trim());
            if (!match.Success)
            {
                return false;
            }

            string macro = match.Groups[1].Value.ToUpperInvariant();
            string timePart = match.Groups[2].Value.Trim();
            DateTime today = DateTime.Today;
            DateTime dateValue;

            if (macro == "@DSSF")
            {
                dateValue = today;
            }
            else if (macro.StartsWith("@DSS+", StringComparison.Ordinal) ||
                     macro.StartsWith("@DSS-", StringComparison.Ordinal))
            {
                if (!int.TryParse(macro.Substring(4), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int offset))
                {
                    return false;
                }
                dateValue = today.AddDays(offset);
            }
            else if (macro == "@DSWD")
            {
                dateValue = today.AddDays(-(int)today.DayOfWeek);
            }
            else if (macro == "@DSWF")
            {
                dateValue = today.AddDays(6 - (int)today.DayOfWeek);
            }
            else if (macro.StartsWith("@DSW+", StringComparison.Ordinal) ||
                     macro.StartsWith("@DSW-", StringComparison.Ordinal))
            {
                if (!int.TryParse(macro.Substring(4), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int offset))
                {
                    return false;
                }
                dateValue = today.AddDays(-(int)today.DayOfWeek + offset);
            }
            else
            {
                return false;
            }

            if (!string.IsNullOrEmpty(timePart))
            {
                if (!TimeSpan.TryParse(timePart, CultureInfo.InvariantCulture, out TimeSpan ts))
                {
                    return false;
                }
                result = dateValue.Date.Add(ts);
            }
            else
            {
                result = dateValue.Date;
            }

            return true;
        }

        internal static bool TryParseJulianDate(string rawContent, out DateTime result)
        {
            result = default;
            if (string.IsNullOrWhiteSpace(rawContent))
            {
                return false;
            }

            var jMatch = JulianDateUnquotedRegex.Match(rawContent.Trim());
            if (!jMatch.Success)
            {
                return false;
            }

            if (!int.TryParse(jMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int year) ||
                year < 1 || year > 9999)
            {
                return false;
            }

            int maxDay = DateTime.IsLeapYear(year) ? 366 : 365;
            if (!int.TryParse(jMatch.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int day) ||
                day < 1 || day > maxDay)
            {
                return false;
            }

            try
            {
                DateTime dt = new DateTime(year, 1, 1).AddDays(day - 1);
                string timePart = jMatch.Groups[3].Value;
                if (!string.IsNullOrEmpty(timePart))
                {
                    if (!TimeSpan.TryParse(timePart, CultureInfo.InvariantCulture, out TimeSpan ts))
                    {
                        return false;
                    }
                    dt = dt.Add(ts);
                }

                result = dt;
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static object ConvertFieldValue(
            string rawValue,
            bool wasQuoted,
            BulkTargetColumn targetColumn,
            long rowNumber = 0,
            Action<BulkValueCoercionSample>? recordCoercion = null)
        {
            if (!wasQuoted)
            {
                if (string.IsNullOrEmpty(rawValue) ||
                    string.Equals(rawValue, "NULL", StringComparison.OrdinalIgnoreCase))
                {
                    return DBNull.Value;
                }

                // Only simple numeric literals are eligible unquoted values in SqlBulkCopy;
                // expressions such as GETDATE(), CAST(...), or arithmetic must fall back to T-SQL.
                if (!IsNumericLiteral(rawValue))
                {
                    throw new BulkCopyNotEligibleException(
                        $"Non-literal SQL expression '{rawValue}' encountered for column '{targetColumn.Name}'.");
                }
            }

            if (targetColumn.IsDateColumn)
            {
                if (wasQuoted)
                {
                    if (string.IsNullOrEmpty(rawValue))
                    {
                        return EnforceDateBounds(new DateTime(1900, 1, 1), rawValue, targetColumn, rowNumber, recordCoercion);
                    }

                    if (TryParseDateMacro(rawValue, out DateTime macroDate))
                    {
                        return EnforceDateBounds(macroDate, rawValue, targetColumn, rowNumber, recordCoercion);
                    }

                    if (TryParseJulianDate(rawValue, out DateTime julianDate))
                    {
                        return EnforceDateBounds(julianDate, rawValue, targetColumn, rowNumber, recordCoercion);
                    }

                    if (DateTime.TryParseExact(rawValue.Trim(), DateParseFormats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out DateTime exactDt) ||
                        DateTime.TryParse(rawValue.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out exactDt))
                    {
                        return EnforceDateBounds(exactDt, rawValue, targetColumn, rowNumber, recordCoercion);
                    }

                    recordCoercion?.Invoke(new BulkValueCoercionSample(
                        rowNumber,
                        targetColumn.Name,
                        rawValue,
                        $"Unrecognized date literal coerced to {(targetColumn.IsNullable ? "NULL" : targetColumn.MinDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))}"));

                    return targetColumn.IsNullable
                        ? DBNull.Value
                        : BoxDateValue(targetColumn.MinDate, targetColumn.ClrType);
                }

                recordCoercion?.Invoke(new BulkValueCoercionSample(
                    rowNumber,
                    targetColumn.Name,
                    rawValue,
                    $"Unquoted literal for date column coerced to {(targetColumn.IsNullable ? "NULL" : targetColumn.MinDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))}"));

                return targetColumn.IsNullable
                    ? DBNull.Value
                    : BoxDateValue(targetColumn.MinDate, targetColumn.ClrType);
            }

            // Also honor @DS* date macros when written into string columns
            if (wasQuoted && rawValue.Length > 0 && rawValue[0] == '@' &&
                TryParseDateMacro(rawValue, out DateTime stringMacroDate))
            {
                return rawValue.IndexOf(' ') >= 0
                    ? stringMacroDate.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                    : stringMacroDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }

            if (targetColumn.ClrType == typeof(string))
            {
                return rawValue;
            }

            string trimmed = rawValue.Trim();
            if (wasQuoted && trimmed.Length == 0)
            {
                if (targetColumn.IsNullable)
                {
                    return DBNull.Value;
                }

                if (targetColumn.ClrType == typeof(bool)) return false;
                if (targetColumn.ClrType == typeof(int)) return 0;
                if (targetColumn.ClrType == typeof(long)) return 0L;
                if (targetColumn.ClrType == typeof(short)) return (short)0;
                if (targetColumn.ClrType == typeof(byte)) return (byte)0;
                if (targetColumn.ClrType == typeof(decimal)) return 0m;
                if (targetColumn.ClrType == typeof(double)) return 0d;
                if (targetColumn.ClrType == typeof(float)) return 0f;
                if (targetColumn.ClrType == typeof(Guid)) return Guid.Empty;
                if (targetColumn.ClrType == typeof(TimeSpan)) return TimeSpan.Zero;
            }

            if (targetColumn.ClrType == typeof(bool))
            {
                string upper = trimmed.ToUpperInvariant();
                return upper switch
                {
                    "1" or "T" or "Y" or "TRUE" or "YES" => true,
                    "0" or "F" or "N" or "FALSE" or "NO" => false,
                    _ => throw new BulkImportDataException(FormatDataConversionError(rowNumber, targetColumn, rawValue))
                };
            }

            if (targetColumn.ClrType == typeof(int))
            {
                if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
                {
                    return v;
                }
                if (decimal.TryParse(trimmed, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out decimal decVal) &&
                    decimal.Truncate(decVal) == decVal &&
                    decVal >= int.MinValue && decVal <= int.MaxValue)
                {
                    return (int)decVal;
                }
                throw new BulkImportDataException(FormatDataConversionError(rowNumber, targetColumn, rawValue));
            }

            if (targetColumn.ClrType == typeof(long))
            {
                if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v))
                {
                    return v;
                }
                if (decimal.TryParse(trimmed, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out decimal decVal) &&
                    decimal.Truncate(decVal) == decVal &&
                    decVal >= long.MinValue && decVal <= long.MaxValue)
                {
                    return (long)decVal;
                }
                throw new BulkImportDataException(FormatDataConversionError(rowNumber, targetColumn, rawValue));
            }

            if (targetColumn.ClrType == typeof(short))
            {
                if (short.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out short v))
                {
                    return v;
                }
                if (decimal.TryParse(trimmed, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out decimal decVal) &&
                    decimal.Truncate(decVal) == decVal &&
                    decVal >= short.MinValue && decVal <= short.MaxValue)
                {
                    return (short)decVal;
                }
                throw new BulkImportDataException(FormatDataConversionError(rowNumber, targetColumn, rawValue));
            }

            if (targetColumn.ClrType == typeof(byte))
            {
                if (byte.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte v))
                {
                    return v;
                }
                if (decimal.TryParse(trimmed, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out decimal decVal) &&
                    decimal.Truncate(decVal) == decVal &&
                    decVal >= byte.MinValue && decVal <= byte.MaxValue)
                {
                    return (byte)decVal;
                }
                throw new BulkImportDataException(FormatDataConversionError(rowNumber, targetColumn, rawValue));
            }

            if (targetColumn.ClrType == typeof(decimal))
            {
                if (decimal.TryParse(trimmed, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out decimal v))
                {
                    return v;
                }
                throw new BulkImportDataException(FormatDataConversionError(rowNumber, targetColumn, rawValue));
            }

            if (targetColumn.ClrType == typeof(double))
            {
                if (double.TryParse(trimmed, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out double v))
                {
                    return v;
                }
                throw new BulkImportDataException(FormatDataConversionError(rowNumber, targetColumn, rawValue));
            }

            if (targetColumn.ClrType == typeof(float))
            {
                if (float.TryParse(trimmed, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out float v))
                {
                    return v;
                }
                throw new BulkImportDataException(FormatDataConversionError(rowNumber, targetColumn, rawValue));
            }

            if (targetColumn.ClrType == typeof(Guid))
            {
                if (Guid.TryParse(trimmed, out Guid g))
                {
                    return g;
                }
                throw new BulkImportDataException(FormatDataConversionError(rowNumber, targetColumn, rawValue));
            }

            if (targetColumn.ClrType == typeof(TimeSpan))
            {
                if (TimeSpan.TryParse(trimmed, CultureInfo.InvariantCulture, out TimeSpan ts))
                {
                    return ts;
                }
                throw new BulkImportDataException(FormatDataConversionError(rowNumber, targetColumn, rawValue));
            }

            return rawValue;
        }

        private static object EnforceDateBounds(
            DateTime dt,
            string rawValue,
            BulkTargetColumn targetColumn,
            long rowNumber,
            Action<BulkValueCoercionSample>? recordCoercion)
        {
            if (dt >= targetColumn.MinDate && dt <= targetColumn.MaxDate)
            {
                return BoxDateValue(dt, targetColumn.ClrType);
            }

            recordCoercion?.Invoke(new BulkValueCoercionSample(
                rowNumber,
                targetColumn.Name,
                rawValue,
                $"Date '{dt:yyyy-MM-dd}' outside {targetColumn.SqlTypeName} range ({targetColumn.MinDate:yyyy-MM-dd}..{targetColumn.MaxDate:yyyy-MM-dd}); coerced to {(targetColumn.IsNullable ? "NULL" : (dt < targetColumn.MinDate ? targetColumn.MinDate : targetColumn.MaxDate).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))}"));

            if (targetColumn.IsNullable)
            {
                return DBNull.Value;
            }

            DateTime clamped = dt < targetColumn.MinDate ? targetColumn.MinDate : targetColumn.MaxDate;
            return BoxDateValue(clamped, targetColumn.ClrType);
        }

        private static string FormatDataConversionError(long rowNumber, BulkTargetColumn targetColumn, string rawValue)
        {
            string rowPrefix = rowNumber > 0 ? $"Row {rowNumber}: " : "";
            return $"{rowPrefix}Invalid {targetColumn.SqlTypeName} literal '{rawValue}' for column '{targetColumn.Name}'.";
        }

        private static object BoxDateValue(DateTime dt, Type targetClrType) =>
            targetClrType == typeof(DateTimeOffset) ? (object)new DateTimeOffset(dt) : dt;

        private static bool IsNumericLiteral(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            int i = 0;
            if (text[i] == '+' || text[i] == '-')
            {
                i++;
                if (i >= text.Length)
                {
                    return false;
                }
            }

            bool hasDigit = false;
            bool hasDot = false;
            bool hasExp = false;

            for (; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch >= '0' && ch <= '9')
                {
                    hasDigit = true;
                }
                else if (ch == '.' && !hasDot && !hasExp)
                {
                    hasDot = true;
                }
                else if ((ch == 'e' || ch == 'E') && !hasExp && hasDigit)
                {
                    hasExp = true;
                    hasDigit = false;
                    if (i + 1 < text.Length && (text[i + 1] == '+' || text[i + 1] == '-'))
                    {
                        i++;
                    }
                }
                else
                {
                    return false;
                }
            }

            return hasDigit;
        }
    }

    internal sealed class SqlImportBulkDataReader : IDataReader
    {
        private readonly FileStream _fileStream;
        private readonly StreamReader _reader;
        private readonly char[] _buffer = new char[65536];
        private int _bufPos;
        private int _bufLen;
        private bool _streamEof;

        private readonly IReadOnlyDictionary<string, BulkTargetColumn> _targetColumnsByName;
        private readonly List<BulkTargetColumn> _outputColumns;
        private readonly Dictionary<string, int> _outputIndexByName;
        private readonly List<string> _defaultColumnOrder;
        private readonly CancellationToken _cancellationToken;

        private string? _targetTableName;
        private string? _viewName;
        private List<string>? _viewColumns;
        private int[] _activeInsertMapping = Array.Empty<int>();
        private bool _insideInsertValues;

        private readonly object[] _currentRow;
        private readonly StringBuilder _fieldBuilder = new StringBuilder(256);
        private readonly StringBuilder _stmtHeaderBuilder = new StringBuilder(2048);

        private bool _disposed;
        private bool _hasCurrentRow;

        private readonly List<BulkValueCoercionSample> _coercionSamples = new List<BulkValueCoercionSample>();

        public long TotalFileBytes { get; }
        public long BytesRead { get; private set; }
        public long RowsRead { get; private set; }
        public long CoercedValueCount { get; private set; }
        public IReadOnlyList<BulkValueCoercionSample> CoercionSamples => _coercionSamples;
        public IReadOnlyList<BulkTargetColumn> OutputColumns => _outputColumns;

        public SqlImportBulkDataReader(
            string filePath,
            IReadOnlyDictionary<string, BulkTargetColumn> targetColumnsByName,
            IReadOnlyList<string> orderedOutputColumnNames,
            IReadOnlyList<string>? initialViewColumns,
            string? initialViewName,
            string? targetTableName,
            CancellationToken cancellationToken)
        {
            _targetColumnsByName = targetColumnsByName;
            _cancellationToken = cancellationToken;
            _viewColumns = initialViewColumns?.ToList();
            _viewName = initialViewName;
            _targetTableName = targetTableName;

            _outputColumns = new List<BulkTargetColumn>(orderedOutputColumnNames.Count);
            _outputIndexByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            _defaultColumnOrder = new List<string>(orderedOutputColumnNames.Count);

            foreach (string colName in orderedOutputColumnNames)
            {
                if (_targetColumnsByName.TryGetValue(colName, out BulkTargetColumn? targetCol) &&
                    !_outputIndexByName.ContainsKey(targetCol.Name))
                {
                    _outputIndexByName[targetCol.Name] = _outputColumns.Count;
                    _outputColumns.Add(targetCol);
                    _defaultColumnOrder.Add(targetCol.Name);
                }
            }

            if (_outputColumns.Count == 0)
            {
                throw new BulkCopyNotEligibleException("No mapped target columns were available for SqlBulkCopy.");
            }

            _currentRow = new object[_outputColumns.Count];

            TotalFileBytes = new FileInfo(filePath).Length;
            _fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536);
            _reader = new StreamReader(_fileStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 65536);
            BytesRead = Math.Min(TotalFileBytes, _reader.CurrentEncoding.GetPreamble().Length);
        }

        public bool Read()
        {
            if (_disposed)
            {
                return false;
            }

            _cancellationToken.ThrowIfCancellationRequested();

            while (true)
            {
                if (_insideInsertValues)
                {
                    if (TryReadNextTupleFromInsert())
                    {
                        _hasCurrentRow = true;
                        RowsRead++;
                        return true;
                    }

                    _insideInsertValues = false;
                }

                if (!AdvanceToNextInsertValues())
                {
                    _hasCurrentRow = false;
                    BytesRead = TotalFileBytes;
                    return false;
                }
            }
        }

        private int PeekChar()
        {
            if (_bufPos < _bufLen)
            {
                return _buffer[_bufPos];
            }

            if (_streamEof)
            {
                return -1;
            }

            _bufLen = _reader.Read(_buffer, 0, _buffer.Length);
            _bufPos = 0;
            if (_bufLen == 0)
            {
                _streamEof = true;
                return -1;
            }

            return _buffer[0];
        }

        private int NextChar()
        {
            int ch = PeekChar();
            if (ch >= 0)
            {
                _bufPos++;
                BytesRead += ch < 0x80 ? 1 : (ch < 0x800 ? 2 : (char.IsSurrogate((char)ch) ? 2 : 3));
                if (BytesRead > TotalFileBytes)
                {
                    BytesRead = TotalFileBytes;
                }
            }
            return ch;
        }

        private void SkipWhitespaceAndComments()
        {
            while (true)
            {
                int ch = PeekChar();
                if (ch < 0)
                {
                    return;
                }

                if (char.IsWhiteSpace((char)ch))
                {
                    NextChar();
                    continue;
                }

                if (ch == '-')
                {
                    NextChar();
                    if (PeekChar() == '-')
                    {
                        NextChar();
                        while (true)
                        {
                            int c = NextChar();
                            if (c < 0 || c == '\n')
                            {
                                break;
                            }
                        }
                        continue;
                    }
                    // Rare standalone '-' outside comments: push back not needed since statement reader handles chars
                    throw new BulkCopyNotEligibleException("Unexpected token '-' outside SQL comment/literal.");
                }

                if (ch == '/')
                {
                    NextChar();
                    if (PeekChar() == '*')
                    {
                        NextChar();
                        int prev = -1;
                        while (true)
                        {
                            int c = NextChar();
                            if (c < 0)
                            {
                                break;
                            }
                            if (prev == '*' && c == '/')
                            {
                                break;
                            }
                            prev = c;
                        }
                        continue;
                    }
                    throw new BulkCopyNotEligibleException("Unexpected token '/' outside SQL comment/literal.");
                }

                return;
            }
        }

        private bool AdvanceToNextInsertValues()
        {
            while (true)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                SkipWhitespaceAndComments();

                int first = PeekChar();
                if (first < 0)
                {
                    return false;
                }

                // Read a non-INSERT statement up to ';' OR read an INSERT header up to VALUES
                _stmtHeaderBuilder.Clear();
                bool inString = false;
                bool inLineComment = false;
                bool inBlockComment = false;
                bool detectedInsert = false;

                while (true)
                {
                    int chInt = NextChar();
                    if (chInt < 0)
                    {
                        break;
                    }

                    char c = (char)chInt;

                    if (inLineComment)
                    {
                        if (c == '\n')
                        {
                            inLineComment = false;
                        }
                        continue;
                    }

                    if (inBlockComment)
                    {
                        if (c == '*' && PeekChar() == '/')
                        {
                            NextChar();
                            inBlockComment = false;
                        }
                        continue;
                    }

                    if (inString)
                    {
                        _stmtHeaderBuilder.Append(c);
                        if (c == '\'')
                        {
                            inString = false;
                        }
                        continue;
                    }

                    if (c == '\'')
                    {
                        inString = true;
                        _stmtHeaderBuilder.Append(c);
                        continue;
                    }

                    if (c == '-' && PeekChar() == '-')
                    {
                        NextChar();
                        inLineComment = true;
                        continue;
                    }

                    if (c == '/' && PeekChar() == '*')
                    {
                        NextChar();
                        inBlockComment = true;
                        continue;
                    }

                    if (c == ';')
                    {
                        string completed = _stmtHeaderBuilder.ToString().Trim();
                        HandleNonInsertStatement(completed);
                        break;
                    }

                    _stmtHeaderBuilder.Append(c);

                    if (!detectedInsert && _stmtHeaderBuilder.Length >= 7 && _stmtHeaderBuilder.Length <= 16)
                    {
                        string prefix = _stmtHeaderBuilder.ToString();
                        if (prefix.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase) &&
                            char.IsWhiteSpace(prefix[6]))
                        {
                            detectedInsert = true;
                        }
                    }

                    if (detectedInsert &&
                        (c == 'S' || c == 's') &&
                        EndsWithValuesKeyword(_stmtHeaderBuilder))
                    {
                        // Confirm next character is delimiter (whitespace or '('), not identifier suffix
                        int nextCh = PeekChar();
                        if (nextCh < 0 || char.IsWhiteSpace((char)nextCh) || nextCh == '(')
                        {
                            ConfigureInsertColumnMapping(_stmtHeaderBuilder.ToString());
                            _insideInsertValues = true;
                            return true;
                        }
                    }
                }

                if (!detectedInsert && _stmtHeaderBuilder.Length > 0 && PeekChar() < 0)
                {
                    string trailing = _stmtHeaderBuilder.ToString().Trim();
                    if (!string.IsNullOrEmpty(trailing))
                    {
                        HandleNonInsertStatement(trailing);
                    }
                    return false;
                }
            }
        }

        private static bool EndsWithValuesKeyword(StringBuilder sb)
        {
            int len = sb.Length;
            if (len < 7)
            {
                return false;
            }

            if (char.ToUpperInvariant(sb[len - 6]) != 'V' ||
                char.ToUpperInvariant(sb[len - 5]) != 'A' ||
                char.ToUpperInvariant(sb[len - 4]) != 'L' ||
                char.ToUpperInvariant(sb[len - 3]) != 'U' ||
                char.ToUpperInvariant(sb[len - 2]) != 'E' ||
                char.ToUpperInvariant(sb[len - 1]) != 'S')
            {
                return false;
            }

            char before = sb[len - 7];
            return !char.IsLetterOrDigit(before) && before != '_';
        }

        private void HandleNonInsertStatement(string stmt)
        {
            if (string.IsNullOrWhiteSpace(stmt))
            {
                return;
            }

            string trimmed = stmt.Trim();
            if (trimmed.StartsWith("@", StringComparison.Ordinal))
            {
                if (string.IsNullOrEmpty(_targetTableName))
                {
                    var m = Regex.Match(trimmed, @"@CREATE\s*\(\s*([^,\s\)]+)", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        _targetTableName = m.Groups[1].Value.Trim('[', ']', ' ');
                    }
                }
                return;
            }

            if (string.Equals(trimmed, "GO", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var viewMatch = Regex.Match(
                trimmed,
                @"CREATE\s+VIEW\s+(?:\[(?<view>[^\]]+)\]|(?<view>[^\s\(]+))\s+AS\s+SELECT\s+(?<cols>.+?)\s+FROM\s+(?:\[(?<table>[^\]]+)\]|(?<table>[^\s\;]+))",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (viewMatch.Success)
            {
                _viewName = viewMatch.Groups["view"].Value.Trim('[', ']', ' ');
                if (string.IsNullOrEmpty(_targetTableName))
                {
                    _targetTableName = viewMatch.Groups["table"].Value.Trim('[', ']', ' ');
                }
                string colsRaw = viewMatch.Groups["cols"].Value.Trim();
                if (!string.IsNullOrEmpty(colsRaw) && colsRaw != "*")
                {
                    _viewColumns = SqlImportBulkReader.SplitColumnList(colsRaw);
                }
                return;
            }

            var dropMatch = Regex.Match(
                trimmed,
                @"^DROP\s+(?<kind>VIEW|TABLE)\s+(?:IF\s+EXISTS\s+)?(?:(?:\[[^\]]+\]|[^\.\s;]+)\.)?(?:\[(?<name>[^\]]+)\]|(?<name>[^\s;]+))",
                RegexOptions.IgnoreCase);
            if (dropMatch.Success)
            {
                string kind = dropMatch.Groups["kind"].Value;
                string droppedName = dropMatch.Groups["name"].Value.Trim('[', ']', ' ');
                bool isSafeViewDrop =
                    string.Equals(kind, "VIEW", StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(_viewName) &&
                     string.Equals(droppedName, _viewName, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(_targetTableName) &&
                     !string.Equals(droppedName, _targetTableName, StringComparison.OrdinalIgnoreCase) &&
                     droppedName.EndsWith("_Load", StringComparison.OrdinalIgnoreCase));

                if (isSafeViewDrop)
                {
                    return;
                }
            }

            throw new BulkCopyNotEligibleException(
                $"Statement '{(trimmed.Length > 60 ? trimmed.Substring(0, 60) + "..." : trimmed)}' requires T-SQL execution.");
        }

        private void ConfigureInsertColumnMapping(string headerBeforeValues)
        {
            var match = Regex.Match(
                headerBeforeValues,
                @"^INSERT\s+(?:INTO\s+)?(?:(?:\[[^\]]+\]|[^\.\s\(\[]+)\.)?(?:\[(?<table>[^\]]+)\]|(?<table>[^\s\(\[]+))(?:\s*\((?<cols>.*?)\))?\s*VALUES\s*$",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            if (!match.Success)
            {
                throw new BulkCopyNotEligibleException("INSERT statement structure requires T-SQL execution.");
            }

            string insertTarget = match.Groups["table"].Value.Trim('[', ']', ' ');
            IReadOnlyList<string> sourceColNames;

            if (match.Groups["cols"].Success && !string.IsNullOrWhiteSpace(match.Groups["cols"].Value))
            {
                sourceColNames = SqlImportBulkReader.SplitColumnList(match.Groups["cols"].Value);
            }
            else if (!string.IsNullOrEmpty(_viewName) &&
                     string.Equals(insertTarget, _viewName, StringComparison.OrdinalIgnoreCase) &&
                     _viewColumns != null && _viewColumns.Count > 0)
            {
                sourceColNames = _viewColumns;
            }
            else if (_viewColumns != null && _viewColumns.Count > 0 &&
                     !string.Equals(insertTarget, _targetTableName, StringComparison.OrdinalIgnoreCase))
            {
                sourceColNames = _viewColumns;
            }
            else
            {
                sourceColNames = _defaultColumnOrder;
            }

            _activeInsertMapping = new int[sourceColNames.Count];
            for (int i = 0; i < sourceColNames.Count; i++)
            {
                if (_outputIndexByName.TryGetValue(sourceColNames[i], out int outIdx))
                {
                    _activeInsertMapping[i] = outIdx;
                }
                else
                {
                    // Column skipped by user or absent from target schema
                    _activeInsertMapping[i] = -1;
                }
            }
        }

        private bool TryReadNextTupleFromInsert()
        {
            while (true)
            {
                int ch = PeekChar();
                if (ch < 0)
                {
                    return false;
                }

                if (char.IsWhiteSpace((char)ch) || ch == ',')
                {
                    NextChar();
                    continue;
                }

                if (ch == ';')
                {
                    NextChar();
                    return false;
                }

                if (ch == '-' || ch == '/')
                {
                    SkipWhitespaceAndComments();
                    continue;
                }

                if (ch == '(')
                {
                    NextChar();
                    ParseTupleValues();
                    return true;
                }

                // Trailing keyword / next statement without semicolon (rare) -> fall back to outer loop
                if (char.IsLetter((char)ch) || ch == '@')
                {
                    return false;
                }

                throw new BulkCopyNotEligibleException($"Unexpected character '{(char)ch}' inside INSERT VALUES.");
            }
        }

        private void ParseTupleValues()
        {
            for (int i = 0; i < _currentRow.Length; i++)
            {
                _currentRow[i] = DBNull.Value;
            }

            int pos = 0;
            while (true)
            {
                (string rawValue, bool wasQuoted, bool endedTuple) = ReadTupleField();

                if (pos >= _activeInsertMapping.Length)
                {
                    throw new BulkCopyNotEligibleException(
                        $"INSERT value count ({pos + 1}) exceeds mapped column count ({_activeInsertMapping.Length}).");
                }

                int outIdx = _activeInsertMapping[pos];
                if (outIdx >= 0)
                {
                    _currentRow[outIdx] = SqlImportBulkReader.ConvertFieldValue(
                        rawValue,
                        wasQuoted,
                        _outputColumns[outIdx],
                        RowsRead + 1,
                        RecordCoercion);
                }
                else if (!wasQuoted && !string.IsNullOrEmpty(rawValue) &&
                         !string.Equals(rawValue, "NULL", StringComparison.OrdinalIgnoreCase))
                {
                    // Non-quoted skipped expression could contain side effects/expressions; validate if non-numeric
                    // (numbers/strings are trivially safe to skip)
                }

                pos++;
                if (endedTuple)
                {
                    break;
                }
            }
        }

        private void RecordCoercion(BulkValueCoercionSample sample)
        {
            CoercedValueCount++;
            if (_coercionSamples.Count < 10)
            {
                _coercionSamples.Add(sample);
            }
        }

        private (string RawValue, bool WasQuoted, bool EndedTuple) ReadTupleField()
        {
            // Skip leading whitespace inside field
            while (true)
            {
                int ch = PeekChar();
                if (ch < 0)
                {
                    throw new BulkCopyNotEligibleException("Unexpected end of file inside INSERT tuple.");
                }
                if (!char.IsWhiteSpace((char)ch))
                {
                    break;
                }
                NextChar();
            }

            int first = PeekChar();
            bool isUnicodePrefix = false;
            if ((first == 'N' || first == 'n'))
            {
                // Peek one ahead by consuming 'N'; if next isn't '\'', append 'N' back into _fieldBuilder as unquoted token
                NextChar();
                if (PeekChar() == '\'')
                {
                    isUnicodePrefix = true;
                    first = '\'';
                }
                else
                {
                    _fieldBuilder.Clear();
                    _fieldBuilder.Append((char)first);
                    return FinishUnquotedField(alreadyStarted: true);
                }
            }

            if (first == '\'')
            {
                NextChar(); // consume opening '\''
                _fieldBuilder.Clear();

                while (true)
                {
                    int ch = NextChar();
                    if (ch < 0)
                    {
                        throw new BulkCopyNotEligibleException("Unterminated string literal inside INSERT tuple.");
                    }

                    if (ch == '\'')
                    {
                        if (PeekChar() == '\'')
                        {
                            NextChar(); // consume escaped '\''
                            _fieldBuilder.Append('\'');
                        }
                        else
                        {
                            break;
                        }
                    }
                    else
                    {
                        _fieldBuilder.Append((char)ch);
                    }
                }

                // Expect whitespace followed by ',' or ')'
                while (true)
                {
                    int tail = PeekChar();
                    if (tail < 0)
                    {
                        throw new BulkCopyNotEligibleException("Unexpected EOF after string literal inside INSERT tuple.");
                    }
                    if (char.IsWhiteSpace((char)tail))
                    {
                        NextChar();
                        continue;
                    }
                    if (tail == ',')
                    {
                        NextChar();
                        return (_fieldBuilder.ToString(), true, false);
                    }
                    if (tail == ')')
                    {
                        NextChar();
                        return (_fieldBuilder.ToString(), true, true);
                    }

                    // Operators like concatenation ('a' + 'b') -> fallback
                    throw new BulkCopyNotEligibleException(
                        $"Expression trailing string literal ('{(char)tail}') requires T-SQL execution.");
                }
            }

            _ = isUnicodePrefix;
            _fieldBuilder.Clear();
            return FinishUnquotedField(alreadyStarted: false);
        }

        private (string RawValue, bool WasQuoted, bool EndedTuple) FinishUnquotedField(bool alreadyStarted)
        {
            while (true)
            {
                int ch = PeekChar();
                if (ch < 0)
                {
                    throw new BulkCopyNotEligibleException("Unexpected EOF inside INSERT tuple.");
                }

                if (ch == ',')
                {
                    NextChar();
                    return (_fieldBuilder.ToString().Trim(), false, false);
                }

                if (ch == ')')
                {
                    NextChar();
                    return (_fieldBuilder.ToString().Trim(), false, true);
                }

                if (ch == '(')
                {
                    // Nested parentheses inside unquoted expression -> e.g. GETDATE()
                    throw new BulkCopyNotEligibleException(
                        $"SQL function call or sub-expression ('{_fieldBuilder}(') requires T-SQL execution.");
                }

                NextChar();
                _fieldBuilder.Append((char)ch);
            }
        }

        // IDataReader implementation
        public int FieldCount => _outputColumns.Count;
        public int Depth => 0;
        public bool IsClosed => _disposed;
        public int RecordsAffected => -1;
        public object this[int i] => GetValue(i);
        public object this[string name] => GetValue(GetOrdinal(name));

        public string GetName(int i) => _outputColumns[i].Name;
        public string GetDataTypeName(int i) => _outputColumns[i].SqlTypeName;
        public Type GetFieldType(int i) => _outputColumns[i].ClrType;
        public int GetOrdinal(string name) => _outputIndexByName.TryGetValue(name, out int idx) ? idx : -1;

        public object GetValue(int i) => _hasCurrentRow ? _currentRow[i] : throw new InvalidOperationException("No current row.");

        public int GetValues(object[] values)
        {
            int count = Math.Min(values.Length, _currentRow.Length);
            Array.Copy(_currentRow, values, count);
            return count;
        }

        public bool IsDBNull(int i) => !_hasCurrentRow || _currentRow[i] is DBNull;

        public bool GetBoolean(int i) => (bool)GetValue(i);
        public byte GetByte(int i) => (byte)GetValue(i);
        public long GetBytes(int i, long fieldOffset, byte[]? buffer, int bufferoffset, int length) => throw new NotSupportedException();
        public char GetChar(int i) => (char)GetValue(i);
        public long GetChars(int i, long fieldoffset, char[]? buffer, int bufferoffset, int length) => throw new NotSupportedException();
        public IDataReader GetData(int i) => throw new NotSupportedException();
        public DateTime GetDateTime(int i) => (DateTime)GetValue(i);
        public decimal GetDecimal(int i) => (decimal)GetValue(i);
        public double GetDouble(int i) => (double)GetValue(i);
        public float GetFloat(int i) => (float)GetValue(i);
        public Guid GetGuid(int i) => (Guid)GetValue(i);
        public short GetInt16(int i) => (short)GetValue(i);
        public int GetInt32(int i) => (int)GetValue(i);
        public long GetInt64(int i) => (long)GetValue(i);
        public string GetString(int i) => (string)GetValue(i);

        public DataTable GetSchemaTable()
        {
            var dt = new DataTable();
            dt.Columns.Add("ColumnName", typeof(string));
            dt.Columns.Add("ColumnOrdinal", typeof(int));
            dt.Columns.Add("DataType", typeof(Type));
            dt.Columns.Add("DataTypeName", typeof(string));
            dt.Columns.Add("AllowDBNull", typeof(bool));

            for (int i = 0; i < _outputColumns.Count; i++)
            {
                var row = dt.NewRow();
                row["ColumnName"] = _outputColumns[i].Name;
                row["ColumnOrdinal"] = i;
                row["DataType"] = _outputColumns[i].ClrType;
                row["DataTypeName"] = _outputColumns[i].SqlTypeName;
                row["AllowDBNull"] = true;
                dt.Rows.Add(row);
            }
            return dt;
        }

        public bool NextResult() => false;

        public void Close() => Dispose();

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _reader.Dispose();
            _fileStream.Dispose();
        }
    }
}

