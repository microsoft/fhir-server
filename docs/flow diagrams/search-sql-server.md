```mermaid
sequenceDiagram
    SearchService->>SqlServerSearchService: SearchOptions
    SqlServerSearchService->>SearchPlanner: Expression
    SearchPlanner->>SqlServerSearchService: SqlSearchPlan
    SqlServerSearchService->>ISearchStatementExecutor: compile and read callbacks
    ISearchStatementExecutor->>SearchSqlEmitter: SqlSearchPlan
    SearchSqlEmitter->>ISearchStatementExecutor: SearchStatement
    ISearchStatementExecutor->>SqlCommand: ExecuteReader
    SqlCommand->>ISearchStatementExecutor: DbDataReader
    ISearchStatementExecutor->>SearchRowReader: DbDataReader
    SearchRowReader->>SqlServerSearchService: SearchRow
    SqlServerSearchService->>SearchService: SearchResult
```

## SQL generation

See [SQL generation](../SqlSearchArchitecture.md#sql-generation) in the SQL Server search architecture.

### Query shape comments

See [query shape comments](../SqlSearchArchitecture.md#query-shape-comments) for annotation formats and query-plan reuse behavior.
