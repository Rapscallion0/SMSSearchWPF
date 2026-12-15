using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;

namespace SMS_Search.Data
{
    public sealed record FieldsCsvImportOptions(
        IReadOnlyDictionary<string, Services.FieldDictionaryEntry> Entries,
        bool PopulateMetadataTables);

    public sealed record CustomRbSqlImportOptions(
        string? RbFieldsSqlPath,
        string? RbTablesSqlPath);

    public sealed record BoundedQueryResult(
        DataTable Data,
        DataTable Schema,
        bool ExceededRowCap);

    public interface IDataRepository
    {
        string GetConnectionString(string server, string database, string? user, string? pass);
        Task<bool> TestConnectionAsync(string server, string database, string? user, string? pass, CancellationToken cancellationToken = default);
        Task<DataTable> ExecuteQueryAsync(string server, string database, string? user, string? pass, string sql, object? parameters = null, CancellationToken cancellationToken = default);
        Task<BoundedQueryResult> ExecuteQueryBoundedAsync(string server, string database, string? user, string? pass, string sql, object? parameters = null, int maxRows = 100_000, CancellationToken cancellationToken = default);
        Task<int> GetQueryCountAsync(string server, string database, string? user, string? pass, string sql, object? parameters, string? filter = null, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<object?[]>> GetQueryPageAsync(string server, string database, string? user, string? pass, string sql, object? parameters, int offset, int limit, string? sortCol, string? sortDir, string? filter = null, CancellationToken cancellationToken = default);
        Task<DataTable> GetQuerySchemaAsync(string server, string database, string? user, string? pass, string sql, object? parameters, CancellationToken cancellationToken = default);
        Task<DbDataReader> GetQueryDataReaderAsync(string server, string database, string? user, string? pass, string sql, object? parameters, CancellationToken cancellationToken = default);
        IEnumerable<string> GetLocalServers();
        Task<IEnumerable<string>> GetServersAsync(CancellationToken cancellationToken = default);
        Task<IEnumerable<string>> GetDatabasesAsync(string server, string? user, string? pass, CancellationToken cancellationToken = default);
        Task<IEnumerable<string>> GetTablesAsync(string server, string database, string? user, string? pass, CancellationToken cancellationToken = default);
        Task<bool> TableExistsAsync(string server, string database, string? user, string? pass, string tableName, CancellationToken cancellationToken = default);
        Task<List<string>> GetColumnDescriptionsAsync(string server, string database, string? user, string? pass, IEnumerable<string> columnNames, CancellationToken cancellationToken = default);
        Task<Dictionary<string, List<string>>> GetDatabaseSchemaAsync(string server, string database, string? user, string? pass, CancellationToken cancellationToken = default);
        Task<long> GetTotalMatchCountAsync(string server, string database, string? user, string? pass, string sql, object? parameters, string? filterClause, string? filterText, Dictionary<string, string?> columnTypes, CancellationToken cancellationToken = default);
        Task<long> GetTotalMatchedCellsCountAsync(string server, string database, string? user, string? pass, string sql, object? parameters, string? filterClause, string? filterText, Dictionary<string, string?> columnTypes, CancellationToken cancellationToken = default);
        Task<long> GetPrecedingMatchCountAsync(string server, string database, string? user, string? pass, string sql, object? parameters, string? filterClause, string? filterText, Dictionary<string, string?> columnTypes, int limitRowIndex, string? sortCol, string? sortDir, CancellationToken cancellationToken = default);
        Task<long> GetPrecedingMatchedCellsCountAsync(string server, string database, string? user, string? pass, string sql, object? parameters, string? filterClause, string? filterText, Dictionary<string, string?> columnTypes, int limitRowIndex, string? sortCol, string? sortDir, CancellationToken cancellationToken = default);
        Task<int> GetMatchRowIndexAsync(string server, string database, string? user, string? pass, string sql, object? parameters, string? filterClause, string searchText, Dictionary<string, string?> columnTypes, int startRowIndex, string? sortCol, string? sortDir, bool forward, CancellationToken cancellationToken = default);
        Task<List<string>> GetAllMatchesAsync(string server, string database, string? user, string? pass, string sql, object? parameters, string? filterClause, string searchText, Dictionary<string, string?> columnTypes, CancellationToken cancellationToken = default);
        /// <summary>
        /// Imports SQL export scripts into <paramref name="targetDatabase"/> using a schema source in precedence order:
        /// <paramref name="templateDatabase"/>, <paramref name="fieldsCsvOptions"/>, <paramref name="customRbSqlOptions"/>, or schema inference.
        /// </summary>
        Task PerformImportProcessAsync(
            string server,
            string? user,
            string? pass,
            string targetDatabase,
            string? templateDatabase,
            System.Collections.Generic.List<string> sqlFiles,
            System.Action<ViewModels.ImportProgressInfo> progressCallback,
            System.Func<string, Task<Services.ExistingTableAction>> tableExistsPromptCallback,
            System.Func<string, List<Models.MissingColumnInfo>, bool, Task<Models.MissingColumnDialogResult>> missingColumnsPromptCallback,
            bool confirmInferredTypes = false,
            FieldsCsvImportOptions? fieldsCsvOptions = null,
            CustomRbSqlImportOptions? customRbSqlOptions = null,
            CancellationToken cancellationToken = default);
        Task<string?> GetDatabaseTemplateAsync(string server, string database, string? user, string? pass, CancellationToken cancellationToken = default);
        Task DropDatabaseAsync(string server, string database, string? user, string? pass, CancellationToken cancellationToken = default);
    }
}
