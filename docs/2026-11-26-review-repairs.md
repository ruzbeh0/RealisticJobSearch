# Suite review repair: R05

Optional debug metrics now create their two queries once through the owning system's `GetEntityQuery`. Repeated updates no longer allocate persistent EntityManager query implementations. Temporary entity/path snapshots use scoped cleanup on return or exception. Default debug behavior and job-search acceptance/retry logic are unchanged.

All 33 existing job-search checks pass. The shared `ReviewFixContracts` harness reads the fresh mod IL to verify cached system-owned queries, no query creation during updates and finally-based snapshot cleanup; its 14 shared checks also cover RWH and SmartTransportation resource ownership.

Official isolated Release/Debug builds passed Unity postprocessing and all three platform outputs with four existing warnings and zero errors. Publish XML and the original local IL postprocessor PID were preserved. No installation, publication or game launch occurred; live CSV metrics and heap behavior remain runtime checks. Evidence: `.tmp/suite-fixes-20261126/rjs` in the parent Repos workspace.
