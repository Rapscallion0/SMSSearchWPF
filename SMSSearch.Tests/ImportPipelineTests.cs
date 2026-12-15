using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using SMS_Search.Data;
using Xunit;

namespace SMSSearch.Tests
{
    public class ImportPipelineTests
    {
        [Fact]
        public void GroupStatementsIntoBatches_RespectsStatementCapCharCapAndNonInsertFlushes()
        {
            var statements = new List<string>
            {
                "INSERT INTO [T] VALUES (1)",
                "INSERT INTO [T] VALUES (2)",
                "INSERT INTO [T] VALUES (3)",
                "INSERT INTO [T] VALUES (4)",
                "CREATE VIEW [V] AS SELECT A FROM [T]",
                "INSERT INTO [T] VALUES (5)",
                "INSERT INTO [T] VALUES ('" + new string('X', 200) + "')",
                "DROP VIEW [V]"
            };

            var batches = DataRepository.GroupStatementsIntoBatches(statements, maxStatementsPerBatch: 3, maxCharsPerBatch: 150);

            Assert.Equal(6, batches.Count);

            // First batch capped at 3 inserts (all small enough)
            Assert.True(batches[0].IsBatchedInserts);
            Assert.Equal(3, batches[0].Statements.Count);
            Assert.Contains("VALUES (1);\nINSERT", batches[0].CombinedSql);

            // 4th insert flushed before CREATE VIEW
            Assert.True(batches[1].IsBatchedInserts);
            Assert.Single(batches[1].Statements);

            // Non-insert isolated in its own batch
            Assert.False(batches[2].IsBatchedInserts);
            Assert.Equal("CREATE VIEW [V] AS SELECT A FROM [T]", batches[2].CombinedSql);

            // Value (5) flushed because next insert exceeds maxCharsPerBatch (150)
            Assert.True(batches[3].IsBatchedInserts);
            Assert.Single(batches[3].Statements);

            // Oversized single insert still emits cleanly in its own batch
            Assert.True(batches[4].IsBatchedInserts);
            Assert.Single(batches[4].Statements);

            // Final DROP VIEW isolated
            Assert.False(batches[5].IsBatchedInserts);
            Assert.Equal("DROP VIEW [V]", batches[5].CombinedSql);
        }

        [Theory]
        [InlineData("INSERT INTO [CL_T_LOAD] VALUES (1)", true)]
        [InlineData("   \r\n\tINSERT [CL_T_LOAD] VALUES (1)", true)]
        [InlineData("-- leading comment\r\nINSERT INTO [T] VALUES (1)", true)]
        [InlineData("/* block comment */ /* second */ INSERT INTO [T] VALUES (1)", true)]
        [InlineData("CREATE VIEW [V] AS SELECT * FROM [T]", false)]
        [InlineData("DROP VIEW [V]", false)]
        [InlineData("   ", false)]
        public void IsInsertStatement_HandlesCommentsWhitespaceAndNonInserts(string sql, bool expected)
        {
            Assert.Equal(expected, DataRepository.IsInsertStatement(sql));
        }

        [Fact]
        public void ProcessDateMacros_TransformsMacrosAndSkipsFastPath()
        {
            const string noMacro = "INSERT INTO [T] VALUES ('ABC', 123)";
            Assert.Same(noMacro, DataRepository.ProcessDateMacros(noMacro));

            string withMacros = "INSERT INTO [T] VALUES ('@DSSF', '@DSS+5', '@DSS-2', '@DSWD', '@DSWF', '@DSSF 12:30:00')";
            string result = DataRepository.ProcessDateMacros(withMacros);

            Assert.DoesNotContain("@DSS", result);
            Assert.DoesNotContain("@DSW", result);
            Assert.Contains("DATEADD(day, +5, GETDATE())", result);
            Assert.Contains("DATEADD(day, -2, GETDATE())", result);
            Assert.Contains("CONVERT(DATETIME,", result);
            Assert.Contains("12:30:00", result);
        }

        [Fact]
        public void ProcessJulianDatesInInsert_ConvertsOnlyDateColumns()
        {
            const string insertSql = "INSERT INTO [T] VALUES ('2026045', '2026045', '2026045 08:15:00')";

            // Fast path when no date columns exist
            Assert.Same(insertSql, DataRepository.ProcessJulianDatesInInsert(insertSql, new List<bool> { false, false, false }));

            // Day 45 of 2026 = 2026-02-14
            string converted = DataRepository.ProcessJulianDatesInInsert(insertSql, new List<bool> { false, true, true });
            Assert.Equal("INSERT INTO [T] VALUES ('2026045','2026-02-14','2026-02-14 08:15:00')", converted);
        }

        [Fact]
        public void ParsingAndInferenceHelpers_RespectCancellationToken()
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            Assert.Throws<OperationCanceledException>(() =>
                DataRepository.SplitSqlStatements("INSERT INTO [T] VALUES (1);", cts.Token));

            Assert.Throws<OperationCanceledException>(() =>
                DataRepository.ParseSqlImportFile("@CREATE(T,0);\nINSERT INTO [T] VALUES (1);", cts.Token));

            Assert.Throws<OperationCanceledException>(() =>
                SqlImportSchemaInferrer.InferColumns(new[] { "INSERT INTO [T] (A) VALUES (1)" }, cts.Token));
        }

        [Fact]
        public void SplitMultiRowInsert_SplitsOverLimitWhilePreservingQuotesAndParens()
        {
            var sb = new StringBuilder("INSERT INTO rb_fields_Load VALUES\n");
            for (int i = 0; i < 1250; i++)
            {
                if (i > 0) sb.Append(",\n");
                sb.Append($"('TAB_{i}','F{i}','Batch user 1 (state), O''Brien, Jr.','dtString')");
            }
            string bigInsert = sb.ToString();

            var chunks = DataRepository.SplitMultiRowInsert(bigInsert, maxRowsPerInsert: 500);

            Assert.Equal(3, chunks.Count);
            Assert.All(chunks, c => Assert.StartsWith("INSERT INTO rb_fields_Load VALUES\n(", c));
            Assert.Equal(500, chunks[0].Split('\n').Length - 1);
            Assert.Equal(500, chunks[1].Split('\n').Length - 1);
            Assert.Equal(250, chunks[2].Split('\n').Length - 1);
            Assert.Contains("'TAB_0'", chunks[0]);
            Assert.Contains("Batch user 1 (state), O''Brien, Jr.", chunks[2]);
            Assert.Contains("'TAB_1249'", chunks[2]);
        }

        [Fact]
        public void SplitMultiRowInsert_ReturnsOriginalWhenAtOrBelowLimit()
        {
            const string smallInsert = "INSERT INTO rb_fields_Load VALUES\n('T1','F1','Desc'),\n('T2','F2','Desc')";
            var chunks = DataRepository.SplitMultiRowInsert(smallInsert, maxRowsPerInsert: 500);

            Assert.Single(chunks);
            Assert.Same(smallInsert, chunks[0]);
        }

        [Fact]
        public void ParseSqlImportFile_SplitsLargeRbFieldsLoadInsertAndPreservesViewOrder()
        {
            var sb = new StringBuilder();
            sb.AppendLine("@CREATE(RB_FIELDS,RBF);");
            sb.AppendLine("CREATE VIEW rb_fields_Load AS SELECT F1452,F1453,F1454,F1458 FROM RB_FIELDS;");
            sb.AppendLine("INSERT INTO rb_fields_Load VALUES");
            for (int i = 0; i < 1100; i++)
            {
                sb.Append($"('ACC_TAB','F{i}','Desc {i}','dtString')");
                sb.AppendLine(i < 1099 ? "," : ";");
            }
            sb.AppendLine("@UPDATE_BATCH(JOB=ADD,TAR=RB_FIELDS,KEY=F1452=:F1452,SRC=SELECT * FROM rb_fields_Load);");
            sb.AppendLine("DROP TABLE rb_fields_Load;");

            var parsed = DataRepository.ParseSqlImportFile(sb.ToString());

            Assert.Equal("RB_FIELDS", parsed.TableName);
            // 1 CREATE VIEW + 22 chunked INSERT statements (50 rows each for 1100 rows) + 1 DROP VIEW = 24
            Assert.Equal(24, parsed.Statements.Count);
            Assert.StartsWith("CREATE VIEW rb_fields_Load", parsed.Statements[0]);
            Assert.True(parsed.Statements.Skip(1).Take(22).All(DataRepository.IsInsertStatement));
            Assert.Equal("DROP VIEW rb_fields_Load", parsed.Statements[23]);
        }

        [Fact]
        public async Task InspectImportFileHeaderAsync_SamplesCltTabBoundedRowsWithoutReadingFullFile()
        {
            string tempFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"clt_sample_{Guid.NewGuid():N}.sql");
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("@CREATE(CLT_TAB,CLT);");
                sb.AppendLine("CREATE VIEW Clt_Load AS SELECT F1148,F902,F1150,F1152,F253,F1155,F1654 FROM CLT_TAB;");
                sb.AppendLine("INSERT INTO Clt_Load VALUES");
                for (int i = 0; i < 2505; i++)
                {
                    sb.Append($"('{i:D6}','MANUAL','O''Brien',1,'2021110 12:30:02','Customer, Name (vip)',12.50)");
                    sb.AppendLine(i < 2504 ? "," : ";");
                }
                sb.AppendLine("@UPDATE_BATCH(JOB=ADD,TAR=CLT_TAB,KEY=F1148=:F1148,SRC=SELECT * FROM Clt_Load);");
                sb.AppendLine("DROP TABLE Clt_Load;");

                await System.IO.File.WriteAllTextAsync(tempFile, sb.ToString());

                var header = await SqlImportBulkReader.InspectImportFileHeaderAsync(tempFile, maxSampleRows: 100);

                Assert.Equal("CLT_TAB", header.TargetTableName);
                Assert.Equal("Clt_Load", header.ViewName);
                Assert.NotNull(header.ViewColumns);
                Assert.Equal(7, header.ViewColumns!.Count);
                Assert.True(header.HasInserts);
                Assert.True(header.HasOnlyBulkSafeStatements);

                // Inferred schema from the 100-row sample still sees all 7 columns + types
                var inferred = SqlImportSchemaInferrer.InferColumns(header.SampleStatements);
                Assert.Equal(7, inferred.Count);
                Assert.Equal(InferredColumnType.Int, inferred[3].Type);
                Assert.Equal(InferredColumnType.DateTime, inferred[4].Type);
                Assert.Equal(InferredColumnType.Decimal, inferred[6].Type);
            }
            finally
            {
                if (System.IO.File.Exists(tempFile)) System.IO.File.Delete(tempFile);
            }
        }

        [Fact]
        public async Task SqlImportBulkDataReader_StreamsTypedValuesDatesMacrosBitAndSkipsColumns()
        {
            string tempFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"bulk_reader_{Guid.NewGuid():N}.sql");
            try
            {
                string sql = @"
@CREATE(CLT_TAB,CLT);
CREATE VIEW Clt_Load AS SELECT F1148, SKIP_ME, F1152, F1654, F253, F1520, F1155, F81 FROM CLT_TAB;

INSERT INTO Clt_Load VALUES
('020000', 'ignore1', 1, 12.34, '2021110 12:30:02', '1967213', 'Customer, ', 'T'),
('020001', 'ignore2', , NULL, '@DSSF', '@DSS-1 08:15:00', N'O''Brien (VIP)', 'F');

@UPDATE_BATCH(JOB=ADD,TAR=CLT_TAB,
KEY=F1148=:F1148,
SRC=SELECT * FROM Clt_Load);

DROP TABLE Clt_Load;
";
                await System.IO.File.WriteAllTextAsync(tempFile, sql);
                var header = await SqlImportBulkReader.InspectImportFileHeaderAsync(tempFile);

                var targetCols = new Dictionary<string, BulkTargetColumn>(StringComparer.OrdinalIgnoreCase)
                {
                    ["F1148"] = new BulkTargetColumn("F1148", "nvarchar"),
                    ["F1152"] = new BulkTargetColumn("F1152", "int"),
                    ["F1654"] = new BulkTargetColumn("F1654", "decimal"),
                    ["F253"] = new BulkTargetColumn("F253", "datetime"),
                    ["F1520"] = new BulkTargetColumn("F1520", "datetime"),
                    ["F1155"] = new BulkTargetColumn("F1155", "nvarchar"),
                    ["F81"] = new BulkTargetColumn("F81", "bit")
                };

                // SKIP_ME is intentionally excluded from orderedOutputColumns
                var orderedOutput = new List<string> { "F1148", "F1152", "F1654", "F253", "F1520", "F1155", "F81" };

                using var reader = new SqlImportBulkDataReader(
                    tempFile,
                    targetCols,
                    orderedOutput,
                    header.ViewColumns,
                    header.ViewName,
                    header.TargetTableName,
                    CancellationToken.None);

                Assert.Equal(7, reader.FieldCount);

                Assert.True(reader.Read());
                Assert.Equal("020000", reader.GetString(0));
                Assert.Equal(1, reader.GetInt32(1));
                Assert.Equal(12.34m, reader.GetDecimal(2));
                Assert.Equal(new DateTime(2021, 4, 20, 12, 30, 2), reader.GetDateTime(3));
                Assert.Equal(new DateTime(1967, 8, 1), reader.GetDateTime(4));
                Assert.Equal("Customer, ", reader.GetString(5));
                Assert.True(reader.GetBoolean(6));

                Assert.True(reader.Read());
                Assert.Equal("020001", reader.GetString(0));
                Assert.True(reader.IsDBNull(1));
                Assert.True(reader.IsDBNull(2));
                Assert.Equal(DateTime.Today, reader.GetDateTime(3));
                Assert.Equal(DateTime.Today.AddDays(-1).Add(new TimeSpan(8, 15, 0)), reader.GetDateTime(4));
                Assert.Equal("O'Brien (VIP)", reader.GetString(5));
                Assert.False(reader.GetBoolean(6));

                Assert.False(reader.Read());
                Assert.Equal(2, reader.RowsRead);
            }
            finally
            {
                if (System.IO.File.Exists(tempFile)) System.IO.File.Delete(tempFile);
            }
        }

        [Fact]
        public async Task SqlImportBulkDataReader_NonLiteralSqlExpressionThrowsBulkCopyNotEligible()
        {
            string tempFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"bulk_fallback_{Guid.NewGuid():N}.sql");
            try
            {
                string sql = @"
CREATE VIEW T_Load AS SELECT F1148, F253 FROM CLT_TAB;
INSERT INTO T_Load VALUES ('020000', GETDATE());
";
                await System.IO.File.WriteAllTextAsync(tempFile, sql);
                var header = await SqlImportBulkReader.InspectImportFileHeaderAsync(tempFile);

                var targetCols = new Dictionary<string, BulkTargetColumn>(StringComparer.OrdinalIgnoreCase)
                {
                    ["F1148"] = new BulkTargetColumn("F1148", "nvarchar"),
                    ["F253"] = new BulkTargetColumn("F253", "datetime")
                };

                using var reader = new SqlImportBulkDataReader(
                    tempFile,
                    targetCols,
                    new List<string> { "F1148", "F253" },
                    header.ViewColumns,
                    header.ViewName,
                    header.TargetTableName,
                    CancellationToken.None);

                Assert.Throws<BulkCopyNotEligibleException>(() => reader.Read());
            }
            finally
            {
                if (System.IO.File.Exists(tempFile)) System.IO.File.Delete(tempFile);
            }
        }

        [Fact]
        public async Task SqlImportBulkDataReader_HonorsCancellationToken()
        {
            string tempFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"bulk_cancel_{Guid.NewGuid():N}.sql");
            try
            {
                await System.IO.File.WriteAllTextAsync(tempFile, "INSERT INTO CLT_TAB (F1148) VALUES ('020000');");
                var targetCols = new Dictionary<string, BulkTargetColumn>(StringComparer.OrdinalIgnoreCase)
                {
                    ["F1148"] = new BulkTargetColumn("F1148", "nvarchar")
                };

                using var cts = new CancellationTokenSource();
                cts.Cancel();

                using var reader = new SqlImportBulkDataReader(
                    tempFile,
                    targetCols,
                    new List<string> { "F1148" },
                    null,
                    null,
                    "CLT_TAB",
                    cts.Token);

                Assert.Throws<OperationCanceledException>(() => reader.Read());
            }
            finally
            {
                if (System.IO.File.Exists(tempFile)) System.IO.File.Delete(tempFile);
            }
        }

        [Fact]
        public void JulianDateParsing_SupportsFullSqlDateTimeRangeAndLeapYears()
        {
            Assert.True(SqlImportBulkReader.TryParseJulianDate("1797103", out DateTime dt1797));
            Assert.Equal(new DateTime(1797, 4, 13), dt1797);

            Assert.True(SqlImportBulkReader.TryParseJulianDate("2020366", out DateTime leapDt));
            Assert.Equal(new DateTime(2020, 12, 31), leapDt);

            Assert.False(SqlImportBulkReader.TryParseJulianDate("2021366", out _));
            Assert.False(SqlImportBulkReader.TryParseJulianDate("0000000", out _));

            string converted = DataRepository.ProcessJulianDatesInInsert(
                "INSERT INTO CLT_TAB (F1520) VALUES ('1797103')",
                new List<bool> { true });
            Assert.Equal("INSERT INTO CLT_TAB (F1520) VALUES ('1797-04-13')", converted);

            var inferred = SqlImportSchemaInferrer.InferColumns(new[]
            {
                "INSERT INTO CLT_TAB (F1520) VALUES ('1797103')"
            });
            Assert.Single(inferred);
            Assert.Equal(InferredColumnType.DateTime, inferred[0].Type);
        }

        [Fact]
        public async Task SqlImportBulkDataReader_HandlesHistoricalJulianDatesOutOfRangeCoercionScientificAndEmptyLiterals()
        {
            string tempFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"bulk_legacy_{Guid.NewGuid():N}.sql");
            try
            {
                string sql = @"
INSERT INTO CLT_TAB (F1520, F253, F1654, F1152, F81) VALUES
('1797103', '2020366', 1.25E-03, '5.00', ''),
('1700103', '1700103', '', '', 'T'),
('0000000', '2021366', -2e+2, 42, '0');
";
                await System.IO.File.WriteAllTextAsync(tempFile, sql);

                var targetCols = new Dictionary<string, BulkTargetColumn>(StringComparer.OrdinalIgnoreCase)
                {
                    ["F1520"] = new BulkTargetColumn("F1520", "datetime", isNullable: true),
                    ["F253"] = new BulkTargetColumn("F253", "datetime", isNullable: false),
                    ["F1654"] = new BulkTargetColumn("F1654", "float", isNullable: true),
                    ["F1152"] = new BulkTargetColumn("F1152", "int", isNullable: false),
                    ["F81"] = new BulkTargetColumn("F81", "bit", isNullable: false)
                };

                using var reader = new SqlImportBulkDataReader(
                    tempFile,
                    targetCols,
                    new List<string> { "F1520", "F253", "F1654", "F1152", "F81" },
                    null,
                    null,
                    "CLT_TAB",
                    CancellationToken.None);

                // Row 1: 1797-04-13, leap day 2020-12-31, scientific notation, '5.00' -> 5, '' -> false on non-null bit
                Assert.True(reader.Read());
                Assert.Equal(new DateTime(1797, 4, 13), reader.GetDateTime(0));
                Assert.Equal(new DateTime(2020, 12, 31), reader.GetDateTime(1));
                Assert.Equal(0.00125d, reader.GetDouble(2), precision: 8);
                Assert.Equal(5, reader.GetInt32(3));
                Assert.False(reader.GetBoolean(4));

                // Row 2: pre-1753 nullable coerced to NULL, non-nullable clamped to 1753-01-01, '' nullable numeric -> NULL, non-null int -> 0
                Assert.True(reader.Read());
                Assert.True(reader.IsDBNull(0));
                Assert.Equal(new DateTime(1753, 1, 1), reader.GetDateTime(1));
                Assert.True(reader.IsDBNull(2));
                Assert.Equal(0, reader.GetInt32(3));
                Assert.True(reader.GetBoolean(4));

                // Row 3: '0000000' -> NULL, '2021366' (non-leap day 366) -> clamped MinDate, -2e+2 -> -200
                Assert.True(reader.Read());
                Assert.True(reader.IsDBNull(0));
                Assert.Equal(new DateTime(1753, 1, 1), reader.GetDateTime(1));
                Assert.Equal(-200d, reader.GetDouble(2), precision: 8);
                Assert.Equal(42, reader.GetInt32(3));
                Assert.False(reader.GetBoolean(4));

                Assert.False(reader.Read());
                Assert.Equal(4, reader.CoercedValueCount);
                Assert.Equal(4, reader.CoercionSamples.Count);
            }
            finally
            {
                if (System.IO.File.Exists(tempFile)) System.IO.File.Delete(tempFile);
            }
        }

        [Fact]
        public async Task SqlImportBulkDataReader_InvalidDataLiteralThrowsBulkImportDataExceptionInsteadOfFallback()
        {
            string tempFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"bulk_baddata_{Guid.NewGuid():N}.sql");
            try
            {
                await System.IO.File.WriteAllTextAsync(tempFile, "INSERT INTO CLT_TAB (F1152) VALUES ('not_an_int');");
                var targetCols = new Dictionary<string, BulkTargetColumn>(StringComparer.OrdinalIgnoreCase)
                {
                    ["F1152"] = new BulkTargetColumn("F1152", "int", isNullable: true)
                };

                using var reader = new SqlImportBulkDataReader(
                    tempFile,
                    targetCols,
                    new List<string> { "F1152" },
                    null,
                    null,
                    "CLT_TAB",
                    CancellationToken.None);

                var ex = Assert.Throws<BulkImportDataException>(() => reader.Read());
                Assert.Contains("F1152", ex.Message);
                Assert.Contains("not_an_int", ex.Message);
            }
            finally
            {
                if (System.IO.File.Exists(tempFile)) System.IO.File.Delete(tempFile);
            }
        }
    }
}

