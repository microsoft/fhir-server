------------------------------ MODULE CapabilityWarmup ------------------------------
EXTENDS Naturals, FiniteSets, TLC

CONSTANTS AtomicProviders, ForegroundRequests, BackgroundRequests, RebuildNotifications, LoopIterations

ForegroundActors == 1..ForegroundRequests
BackgroundActors == 11..(10 + BackgroundRequests)
RebuildActors == 21..(20 + RebuildNotifications)
WarmupActor == 100
RebuilderActor == 101
DisposeActor == 102
NoSnapshot == 99
BuilderLimit == ForegroundRequests + BackgroundRequests + 1

\* This is the PR implementation only. See README.md for the C# mapping and assumptions.
\* run.sh translates this source into generated/CapabilityWarmup.tla before running TLC.
(* --algorithm Capability
variables
    worldVersion = 0,
    nextBuilder = 1,
    builderVersion = [b \in 1..BuilderLimit |-> 0],
    independentRuns = [b \in 1..BuilderLimit |-> 0],
    dependentRuns = [b \in 1..BuilderLimit |-> 0],
    builder = 0,
    warmBuilder = 0,
    startupOwner = 0,
    startupSnapshot = NoSnapshot,
    backgroundSnapshot = NoSnapshot,
    metadata = NoSnapshot,
    cancelled = FALSE,
    ctsDisposed = FALSE,
    rebuilderStarted = FALSE,
    warmupStarted = FALSE,
    \* History below records property obligations, not additional production state.
    completedRebuilds = {},
    healedVersion = 0,
    successfulWarmBuilders = {},
    warmBuilders = {},
    backgroundBuilders = {},
    adoptedBuilders = {},
    publishedSnapshots = {},
    metadataResponses = {},
    warmupTouchedDisposedSource = FALSE;

define
    Max(S) == IF S = {} THEN 0 ELSE CHOOSE x \in S : \A y \in S : x >= y
    CompletedVersion == Max(completedRebuilds)

    AdoptOnlyComplete == adoptedBuilders \subseteq successfulWarmBuilders
    ProvidersOnce == \A p \in publishedSnapshots : p.independent = 1 /\ p.dependent = 1
    BgNeverConsumesWarm ==
        /\ backgroundBuilders \cap warmBuilders = {}
        /\ \A b \in warmBuilders : dependentRuns[b] > 0 => b \in adoptedBuilders
    FreshSnapshot == \A p \in publishedSnapshots : p.version >= p.required
    \* Stronger than snapshot freshness. A rebuild can finish between Build and publication.
    FreshPublish == \A p \in publishedSnapshots : p.version >= p.requiredAtPublication
    FreshMetadata == \A response \in metadataResponses : response.version >= response.required
    MetadataAfterHeal == \A response \in metadataResponses : response.version >= response.healed
    NoPendingAdopted == startupOwner = 0 => warmBuilder \notin adoptedBuilders
    NoWarmupAfterDispose == ~warmupTouchedDisposedSource
    WarmTaskLifetime == ctsDisposed /\ warmupStarted => pc[WarmupActor] = "Done"
end define;

fair process request \in ForegroundActors
variables requiredVersion = 0, requiredHeal = 0, adoptedHere = FALSE,
          providerVersion = 0, snapshotVersion = 0, snapshotRequirement = 0;
begin
RequestCheckCache:
    requiredVersion := CompletedVersion;
    requiredHeal := healedVersion;
    if metadata # NoSnapshot then
        metadataResponses := metadataResponses \cup
            {[version |-> metadata, required |-> requiredVersion, healed |-> requiredHeal]};
        goto Done;
    elsif startupSnapshot # NoSnapshot then
        goto RequestBuildMetadata;
    end if;
RequestAcquireStartup:
    await startupOwner = 0;
    startupOwner := self;
RequestRecheckStartup:
    if startupSnapshot # NoSnapshot then
        startupOwner := 0;
        goto RequestBuildMetadata;
    end if;
RequestChooseBuilder:
    if warmBuilder # 0 then
        assert warmBuilder \in successfulWarmBuilders /\
               independentRuns[warmBuilder] = 1 /\ dependentRuns[warmBuilder] = 0;
        builder := warmBuilder;
        adoptedHere := TRUE;
        adoptedBuilders := adoptedBuilders \cup {warmBuilder};
    else
        builder := nextBuilder;
        nextBuilder := nextBuilder + 1;
    end if;
RequestClearWarmBuilder: if adoptedHere then warmBuilder := 0; end if;
RequestRunProviders:
    either
        if adoptedHere then
            dependentRuns[builder] := dependentRuns[builder] + 1;
        elsif AtomicProviders then
            builderVersion[builder] := worldVersion ||
            independentRuns[builder] := independentRuns[builder] + 1 ||
            dependentRuns[builder] := dependentRuns[builder] + 1;
        else
            providerVersion := worldVersion;
        RequestWriteProviders:
            builderVersion[builder] := providerVersion;
            independentRuns[builder] := independentRuns[builder] + 1;
            dependentRuns[builder] := dependentRuns[builder] + 1;
        end if;
    or
        startupOwner := 0;
        goto Done;
    end either;
RequestReadSnapshot:
    snapshotVersion := builderVersion[builder];
    snapshotRequirement := CompletedVersion;
RequestPublishSnapshot:
    startupSnapshot := snapshotVersion;
    backgroundSnapshot := snapshotVersion;
    publishedSnapshots := publishedSnapshots \cup
        {[version |-> snapshotVersion, required |-> snapshotRequirement,
          requiredAtPublication |-> CompletedVersion,
          independent |-> independentRuns[builder], dependent |-> dependentRuns[builder]]};
RequestStartRebuilder:
    rebuilderStarted := TRUE;
RequestReleaseStartup:
    startupOwner := 0;
RequestBuildMetadata:
    await TRUE;
    metadata := builderVersion[builder];
    metadataResponses := metadataResponses \cup
        {[version |-> builderVersion[builder], required |-> requiredVersion, healed |-> requiredHeal]};
end process;

fair process backgroundJob \in BackgroundActors
variables backgroundProviderVersion = 0;
begin
BackgroundCheckCache:
    if startupSnapshot # NoSnapshot \/ backgroundSnapshot # NoSnapshot then goto Done; end if;
BackgroundAcquireStartup:
    await startupOwner = 0;
    startupOwner := self;
BackgroundRecheckStartup:
    if startupSnapshot # NoSnapshot then
        startupOwner := 0;
        goto Done;
    end if;
BackgroundCreateBuilder:
    builder := nextBuilder;
    backgroundBuilders := backgroundBuilders \cup {nextBuilder};
    nextBuilder := nextBuilder + 1;
BackgroundRunProviders:
    either
        if AtomicProviders then
            builderVersion[builder] := worldVersion ||
            independentRuns[builder] := independentRuns[builder] + 1 ||
            dependentRuns[builder] := dependentRuns[builder] + 1;
        else
            backgroundProviderVersion := worldVersion;
        BackgroundWriteProviders:
            builderVersion[builder] := backgroundProviderVersion;
            independentRuns[builder] := independentRuns[builder] + 1;
            dependentRuns[builder] := dependentRuns[builder] + 1;
        end if;
    or
        skip;
    end either;
BackgroundPublishSnapshot:
    backgroundSnapshot := builderVersion[builder];
    startupOwner := 0;
end process;

fair process warmup = WarmupActor
variables allocatedWarmBuilder = 0, warmupSucceeded = FALSE, warmupProviderVersion = 0;
begin
WarmupStart:
    if cancelled then goto Done; else warmupStarted := TRUE; end if;
WarmupReadToken:
    if ctsDisposed then
        warmupTouchedDisposedSource := TRUE;
        goto Done;
    end if;
WarmupAcquireStartup:
    await startupOwner = 0 \/ cancelled;
    if cancelled then goto Done; else startupOwner := WarmupActor; end if;
WarmupCheckNeeded:
    if startupSnapshot # NoSnapshot \/ warmBuilder # 0 then
        startupOwner := 0;
        goto Done;
    end if;
WarmupCreateBuilder:
    warmBuilders := warmBuilders \cup {nextBuilder};
    allocatedWarmBuilder := nextBuilder;
    nextBuilder := nextBuilder + 1;
WarmupPublishBuilder:
    \* Rebuild notifications must see this builder while its providers run.
    warmBuilder := allocatedWarmBuilder;
WarmupRunProviders:
    either
        if AtomicProviders then
            builderVersion[allocatedWarmBuilder] := worldVersion ||
            independentRuns[allocatedWarmBuilder] := independentRuns[allocatedWarmBuilder] + 1;
            warmupSucceeded := TRUE;
            successfulWarmBuilders := successfulWarmBuilders \cup {allocatedWarmBuilder};
        else
            warmupProviderVersion := worldVersion;
        WarmupWriteProviders:
            builderVersion[allocatedWarmBuilder] := warmupProviderVersion;
            independentRuns[allocatedWarmBuilder] := independentRuns[allocatedWarmBuilder] + 1;
            warmupSucceeded := TRUE;
            successfulWarmBuilders := successfulWarmBuilders \cup {allocatedWarmBuilder};
        end if;
    or
        warmupSucceeded := FALSE;
    end either;
WarmupDiscardFailed:
    if ~warmupSucceeded then warmBuilder := 0; end if;
WarmupReleaseStartup:
    startupOwner := 0;
end process;

fair process rebuild \in RebuildActors
variables notificationVersion = 0, pendingBuilder = 0, currentBuilder = 0;
begin
RebuildAnnounceChange:
    worldVersion := worldVersion + 1;
    notificationVersion := worldVersion;
RebuildReadWarm: pendingBuilder := warmBuilder;
RebuildReadCurrent: currentBuilder := builder;
RebuildSyncWarm:
    if pendingBuilder # 0 then builderVersion[pendingBuilder] := worldVersion; end if;
RebuildSyncCurrent:
    if currentBuilder # 0 /\ currentBuilder # pendingBuilder then
        builderVersion[currentBuilder] := worldVersion;
    end if;
RebuildInvalidateMetadata:
    metadata := NoSnapshot;
    completedRebuilds := completedRebuilds \cup {notificationVersion};
end process;

fair process rebuilder = RebuilderActor
variables iteration = 0, syncedVersion = 0;
begin
LoopAwaitStartup:
    await rebuilderStarted \/ \A f \in ForegroundActors : pc[f] = "Done";
    if ~rebuilderStarted then goto Done; end if;
LoopNextIteration:
    while iteration < LoopIterations do
    LoopCheckCancellation:
        if cancelled then goto Done; end if;
    LoopSyncBuilder:
        either
            if builder # 0 then
                builderVersion[builder] := worldVersion;
                syncedVersion := worldVersion;
            end if;
        or
            await cancelled;
        end either;
    LoopAwaitMetadata:
        if cancelled then goto Done; end if;
    LoopInvalidateMetadata:
        metadata := NoSnapshot;
        healedVersion := Max({healedVersion, syncedVersion});
        iteration := iteration + 1;
    end while;
end process;

fair process dispose = DisposeActor
variables awaitRebuilder = FALSE, awaitWarmup = FALSE;
begin
DisposeCancel:
    cancelled := TRUE;
DisposeReadRebuilder:
    awaitRebuilder := rebuilderStarted;
DisposeAwaitRebuilder:
    if awaitRebuilder then await pc[RebuilderActor] = "Done"; end if;
DisposeReadWarmup:
    awaitWarmup := warmupStarted;
DisposeAwaitWarmup: if awaitWarmup then await pc[WarmupActor] = "Done"; end if;
DisposeTokenSource:
    ctsDisposed := TRUE;
end process;

end algorithm; *)

DisposeTerminates == <>(pc[DisposeActor] = "Done")
=============================================================================
