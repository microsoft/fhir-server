```mermaid
sequenceDiagram
    SearchService->>SqlServerSearchService: SearchOptions
    SqlServerSearchService->>SearchPlanner: SearchCompilationInput and Expression
    SearchPlanner-->>SqlServerSearchService: SqlSearchPlan
    alt MatchFilter.Empty
        SqlServerSearchService-->>SearchService: Empty result without SQL
    else Compiled search
        SqlServerSearchService->>ISearchStatementExecutor: ExecuteAsync(compile, read)
        loop SemiJoin first, KeyJoin on retry after error 8623
            ISearchStatementExecutor->>SearchSqlEmitter: Compile callback with plan and physical strategy
            SearchSqlEmitter-->>ISearchStatementExecutor: SearchStatement
            ISearchStatementExecutor->>SqlCommand: ExecuteReaderAsync
            SqlCommand-->>ISearchStatementExecutor: DbDataReader
        end
        ISearchStatementExecutor->>SearchRowReader: Read callback with reader and ResultShape
        SearchRowReader-->>SqlServerSearchService: SearchRow
        SqlServerSearchService-->>SearchService: SearchResult
    end
```

## SQL generation

See [SQL generation](../SqlSearchArchitecture.md#sql-generation) in the SQL Server search architecture.

### Query shape comments

See [query shape comments](../SqlSearchArchitecture.md#query-shape-comments) for annotation formats and query-plan reuse behavior.
