```mermaid
%%{init: {'theme': 'neutral' } }%%
flowchart LR
SearchOptionsFactory -- Expression --> SqlServerSearchService

subgraph Fhir.Core

    SearchOptionsFactory
end

subgraph Fhir.SqlServer

    SqlServerSearchService -- Expression --> SearchPlanner

    SearchPlanner -- SqlSearchPlan --> SearchSqlEmitter

    SearchSqlEmitter

    subgraph SearchPlanner

        CompartmentSearchRewriter -- UnionExpression --> MatchFilterLowering
        MatchFilterLowering -- MatchFilter --> ScopeExtraction
    end
end
```