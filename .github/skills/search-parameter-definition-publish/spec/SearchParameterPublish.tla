----------------------- MODULE SearchParameterPublish -----------------------
(*
 * TLA+/PlusCal formal model of SearchParameterDefinitionBuildSession staging,
 * Publish() ordering, LoadSearchParamsFromDataStore() two-phase composite
 * staging + duplicate-URL guard, DeleteSearchParameter() bucket-before-URL
 * retirement, and lock-free readers in SearchParameterDefinitionManager.
 *
 * Source files modeled:
 *   - src/Microsoft.Health.Fhir.Core/Features/Definition/SearchParameterDefinitionBuildSession.cs
 *       GetOrCreate(): 61-79, Apply(): 93-125, Publish(): 127-175, BuildBuckets(): 187-348
 *   - src/Microsoft.Health.Fhir.Core/Features/Definition/SearchParameterDefinitionBuilder.cs
 *       ValidateAndGetFlattenedList(): 105-310, ValidationResult.PublishResolutions(): 335-351
 *   - src/Microsoft.Health.Fhir.Core/Features/Definition/SearchParameterDefinitionManager.cs
 *       _writeLock: 53, GetSearchParameters(): 142-156, TryGetFromTypeLookup(): 541-560,
 *       AddNewSearchParameters(): 255-272, DeleteSearchParameter(): 296-326,
 *       LoadSearchParamsFromDataStore(): 380-487
 *
 * Fault-injection constants (all FALSE in the faithful model; set individually
 * to TRUE by check-mutations.sh to verify every invariant can fail):
 *   - BugPublishBucketsBeforeUrls      : Publish writes TypeLookup before UrlLookup
 *   - BugPublishUrlsBeforeResolutions  : Publish writes UrlLookup before PublishResolutions()
 *   - BugDeleteUrlBeforeBuckets        : DeleteSearchParameter removes UrlLookup before TypeLookup
 *   - BugMutateOnFailedApply           : Apply mutates existing _profile Type before validation succeeds
 *   - BugNoCompositeStaging            : LoadSearchParamsFromDataStore skips non-composite-first staging
 *   - BugNoDuplicateUrlGuard           : LoadSearchParamsFromDataStore omits loadedUrls duplicate check
 *   - BugLeakSessionUrlDuringApply     : Apply writes staged URL into UrlLookup before Publish()
 *)

EXTENDS Integers, Sequences, FiniteSets, TLC

CONSTANTS
    BugPublishBucketsBeforeUrls,
    BugPublishUrlsBeforeResolutions,
    BugDeleteUrlBeforeBuckets,
    BugMutateOnFailedApply,
    BugNoCompositeStaging,
    BugNoDuplicateUrlGuard,
    BugLeakSessionUrlDuringApply

(*--algorithm SearchParameterPublish

variables
    \* Shared state in SearchParameterDefinitionManager
    writeLock = "none",
    \* Pre-existing live SearchParameterInfo: "u_prof" represents an existing _profile entry
    \* with Type = Reference (e.g., injected before a session re-applies and fixes it to Uri).
    urlLookup = {"u_prof"},
    typeLookup = [t \in {"Resource", "Patient"} |->
                    [c \in {"c_prof", "c_custom", "c_comp"} |->
                        IF c = "c_prof" THEN {"u_prof"} ELSE {}]],
    spProfileType = "Reference",          \* "Reference" | "Uri" (mutable field on live u_prof)
    spCompResolved = "none",              \* "none" | "u_comp_target" (mutable field on u_comp)

    \* Private SearchParameterDefinitionBuildSession state (held by DataStoreLoader under _writeLock)
    inSession = FALSE,
    sessUrls = {},
    sessBuckets = [t \in {"Resource", "Patient"} |->
                     [c \in {"c_prof", "c_custom", "c_comp"} |-> {}]],
    sessCompResolved = "none",
    sessProfileFixPending = FALSE,

    \* DataStoreLoader progress & accounting
    paginationAborted = FALSE,
    loaderDone = FALSE,
    loadedUrls = {},
    acceptedCount = [u \in {"u_prof", "u_comp_target", "u_comp", "u_bad"} |-> 0],
    queue = <<>>,
    idx = 1,

    \* RuntimeWriter tracking (DeleteSearchParameter + failed AddNewSearchParameters touching u_prof)
    writerDone = FALSE,
    profileFixPublished = FALSE,

    \* LockFreeReader observations
    readerObservedUnresolved = FALSE;

define
    Types == {"Resource", "Patient"}
    Codes == {"c_prof", "c_custom", "c_comp"}
    Urls == {"u_prof", "u_comp_target", "u_comp", "u_bad"}

    TypeOK ==
        /\ writeLock \in {"none", "loader", "writer"}
        /\ urlLookup \subseteq Urls
        /\ \A t \in Types, c \in Codes : typeLookup[t][c] \subseteq Urls
        /\ spProfileType \in {"Reference", "Uri"}
        /\ spCompResolved \in {"none", "u_comp_target"}
        /\ inSession \in BOOLEAN
        /\ sessUrls \subseteq Urls
        /\ sessCompResolved \in {"none", "u_comp_target"}
        /\ sessProfileFixPending \in BOOLEAN
        /\ paginationAborted \in BOOLEAN
        /\ loaderDone \in BOOLEAN
        /\ loadedUrls \subseteq Urls
        /\ \A u \in Urls : acceptedCount[u] \in 0..2
        /\ writerDone \in BOOLEAN
        /\ profileFixPublished \in BOOLEAN
        /\ readerObservedUnresolved \in BOOLEAN

    \* INVARIANT 1: Every URL in any TypeLookup bucket exists in UrlLookup.
    \* Guards Publish() (UrlLookup before TypeLookup) and DeleteSearchParameter() (TypeLookup before UrlLookup).
    NoDanglingBucketReference ==
        \A t \in Types, c \in Codes :
            typeLookup[t][c] \subseteq urlLookup

    \* INVARIANT 2: A published composite SearchParameter in UrlLookup always has its component resolved.
    \* Guards Publish() calling PublishResolutions() before inserting into UrlLookup.
    NoUnresolvedCompositePublished ==
        "u_comp" \in urlLookup => spCompResolved = "u_comp_target"

    \* INVARIANT 3: Existing _profile SearchParameterInfo.Type is never mutated to Uri
    \* by a failed or unpublished Apply().
    NoUnpublishedProfileMutation ==
        (~profileFixPublished) => (spProfileType = "Reference")

    \* INVARIANT 4: While DataStoreLoader is inside Apply() staging (before Publish),
    \* no staged custom URL or custom bucket leaks into shared UrlLookup or TypeLookup.
    NoUnpublishedSessionLeak ==
        inSession =>
            /\ ("u_comp_target" \notin urlLookup)
            /\ ("u_comp" \notin urlLookup)
            /\ (typeLookup["Patient"]["c_custom"] = {})
            /\ (typeLookup["Patient"]["c_comp"] = {})

    \* INVARIANT 5: Lock-free readers never observe an unresolved composite definition.
    ReaderNeverSeesUnresolved ==
        ~readerObservedUnresolved

    \* INVARIANT 6: LoadSearchParamsFromDataStore never accepts the same stored URL twice.
    NoDuplicateStoredUrlAccepted ==
        \A u \in Urls : acceptedCount[u] <= 1

    \* INVARIANT 7: When LoadSearchParamsFromDataStore completes without pagination abort,
    \* a composite stored before its custom component was still staged and resolved.
    CompositeResolvedAfterLoad ==
        (loaderDone /\ ~paginationAborted) => (spCompResolved = "u_comp_target")
end define;

\* =========================================================================
\* Process 1: LoadSearchParamsFromDataStore + BuildSession (Apply / Publish)
\* SearchParameterDefinitionManager.cs:380-487
\* SearchParameterDefinitionBuildSession.cs:93-175
\* =========================================================================
process DataStoreLoader = "loader"
variables entry = "u_bad";
begin
    \* Lock-free pagination phase (SearchParameterDefinitionManager.cs:388-419).
    \* Models raw page order where composite precedes its custom component,
    \* followed by a duplicate stored URL and an invalid entry.
    LoaderPaginate:
        either
            \* Pagination fails mid-fetch: throws before acquiring _writeLock.
            paginationAborted := TRUE;
            loaderDone := TRUE;
            goto LoaderEnd;
        or
            \* Acquire _writeLock (SearchParameterDefinitionManager.cs:423).
            await writeLock = "none";
            writeLock := "loader";
            inSession := TRUE;
            if BugNoCompositeStaging then
                queue := << "u_comp", "u_comp_target", "u_comp_target", "u_bad" >>;
            else
                \* Non-composites staged before composites (SearchParameterDefinitionManager.cs:434-446).
                queue := << "u_comp_target", "u_comp_target", "u_bad", "u_comp" >>;
            end if;
            idx := 1;
        end either;

    LoaderApplyLoop:
        while idx <= Len(queue) do
            entry := queue[idx];
            idx := idx + 1;
            if (~BugNoDuplicateUrlGuard) /\ (entry \in loadedUrls) then
                \* Duplicate stored URL throws InvalidOperationException, caught & skipped (Manager:467-470).
                skip;
            elsif entry = "u_bad" then
                \* Invalid entry touches existing _profile in pass 1, then fails validation.
                \* Faithful code defers the fix and discards _pending in finally (BuildSession:121-124).
                if BugMutateOnFailedApply then
                    spProfileType := "Uri";
                end if;
            elsif entry = "u_comp_target" then
                \* Valid custom non-composite SP: staged privately in session (BuildSession:99-119).
                sessUrls := sessUrls \cup {"u_comp_target"};
                sessBuckets["Patient"]["c_custom"] := {"u_comp_target"};
                if BugLeakSessionUrlDuringApply then
                    urlLookup := urlLookup \cup {"u_comp_target"};
                end if;
                loadedUrls := loadedUrls \cup {"u_comp_target"};
                acceptedCount["u_comp_target"] := acceptedCount["u_comp_target"] + 1;
            elsif entry = "u_comp" then
                \* Composite resolves component via session.TryGetValue (_pending / _urls / _urlLookup).
                if "u_comp_target" \in (sessUrls \cup urlLookup) then
                    sessUrls := sessUrls \cup {"u_comp"};
                    sessBuckets["Patient"]["c_comp"] := {"u_comp"};
                    sessCompResolved := "u_comp_target";
                    loadedUrls := loadedUrls \cup {"u_comp"};
                    acceptedCount["u_comp"] := acceptedCount["u_comp"] + 1;
                else
                    \* Component missing -> InvalidDefinitionException caught & skipped.
                    skip;
                end if;
            end if;
        end while;

    \* Publish() split into separate phase steps matching SearchParameterDefinitionBuildSession.cs:127-175.
    \* LockFreeReader can interleave between EVERY phase below.
    LoaderBeginPublish:
        inSession := FALSE;
        if BugPublishBucketsBeforeUrls then
            \* Broken variant: publishes TypeLookup buckets BEFORE UrlLookup.
            typeLookup["Patient"]["c_custom"] := sessBuckets["Patient"]["c_custom"] ||
            typeLookup["Patient"]["c_comp"] := sessBuckets["Patient"]["c_comp"];
        elsif BugPublishUrlsBeforeResolutions then
            \* Broken variant: publishes UrlLookup BEFORE PublishResolutions().
            urlLookup := urlLookup \cup sessUrls;
        else
            \* Faithful Step 1: PublishResolutions() (BuildSession:141-144) before UrlLookup.
            spCompResolved := sessCompResolved;
        end if;

    LoaderPublishStep2:
        if BugPublishBucketsBeforeUrls then
            spCompResolved := sessCompResolved;
        elsif BugPublishUrlsBeforeResolutions then
            spCompResolved := sessCompResolved;
        else
            \* Faithful Step 2: write _urlLookup (BuildSession:146-149) before _typeLookup.
            urlLookup := urlLookup \cup sessUrls;
        end if;

    LoaderPublishStep3:
        if BugPublishBucketsBeforeUrls then
            urlLookup := urlLookup \cup sessUrls;
        else
            \* Faithful Step 3: write _typeLookup buckets (BuildSession:156-166).
            typeLookup["Patient"]["c_custom"] := sessBuckets["Patient"]["c_custom"] ||
            typeLookup["Patient"]["c_comp"] := sessBuckets["Patient"]["c_comp"];
        end if;

    LoaderReleaseLock:
        loaderDone := TRUE;
        writeLock := "none";

    LoaderEnd:
        skip;
end process;

\* =========================================================================
\* Process 2: Runtime writer (DeleteSearchParameter + failing AddNewSearchParameters)
\* SearchParameterDefinitionManager.cs:255-272, 296-326
\* =========================================================================
process RuntimeWriter = "writer"
begin
    WriterStart:
        await writeLock = "none";
        writeLock := "writer";
        either
            \* Branch A: DeleteSearchParameter("u_comp_target") once present in UrlLookup.
            if "u_comp_target" \in urlLookup then
                if BugDeleteUrlBeforeBuckets then
                    \* Broken variant: removes from UrlLookup BEFORE clearing TypeLookup buckets.
                    urlLookup := urlLookup \ {"u_comp_target"};
                else
                    \* Faithful Step 1 (Manager:308-316): clear TypeLookup buckets BEFORE UrlLookup.TryRemove.
                    typeLookup["Patient"]["c_custom"] := typeLookup["Patient"]["c_custom"] \ {"u_comp_target"};
                end if;
            end if;
        or
            \* Branch B: Failing AddNewSearchParameters batch touching existing _profile.
            \* Must not mutate spProfileType before Publish().
            if BugMutateOnFailedApply then
                spProfileType := "Uri";
            end if;
            goto WriterRelease;
        end either;

    WriterDeleteStep2:
        if BugDeleteUrlBeforeBuckets then
            typeLookup["Patient"]["c_custom"] := typeLookup["Patient"]["c_custom"] \ {"u_comp_target"};
        else
            \* Faithful Step 2 (Manager:318): UrlLookup.TryRemove(url, out _).
            urlLookup := urlLookup \ {"u_comp_target"};
        end if;

    WriterRelease:
        writerDone := TRUE;
        writeLock := "none";
end process;

\* =========================================================================
\* Process 3: Lock-free reader (TryGetFromTypeLookup / GetSearchParameter)
\* SearchParameterDefinitionManager.cs:142-220, 541-560
\* Reads TypeLookup and UrlLookup WITHOUT acquiring _writeLock.
\* =========================================================================
process LockFreeReader = "reader"
variables sampledBucket = {};
begin
    ReaderStep1:
        \* Reads composite bucket from TypeLookup OR probes UrlLookup directly without _writeLock.
        either
            sampledBucket := typeLookup["Patient"]["c_comp"];
        or
            sampledBucket := typeLookup["Patient"]["c_custom"];
        or
            if "u_comp" \in urlLookup /\ spCompResolved = "none" then
                readerObservedUnresolved := TRUE;
            end if;
            goto ReaderDone;
        end either;

    ReaderStep2:
        \* Second atomic step: dereferences sampled URLs against UrlLookup (Manager:551-557).
        \* If a concurrent DeleteSearchParameter removed u_comp_target between Step1 and Step2,
        \* TryGetValue cleanly returns FALSE (no crash). If u_comp is found, its component
        \* resolution must already be populated.
        if "u_comp" \in (sampledBucket \cap urlLookup) /\ spCompResolved = "none" then
            readerObservedUnresolved := TRUE;
        end if;

    ReaderDone:
        skip;
end process;

end algorithm; *)
=============================================================================
