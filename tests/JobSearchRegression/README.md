# Job search regression checks

Run from the repository root with the installed .NET 11 SDK:

```powershell
dotnet run --project tests/JobSearchRegression/JobSearchRegression.csproj --configuration Release
```

The harness links the production acceptance gate, retry throttle, component serialization and Harmony prefix. Its engine contract doubles defer job execution until completion and component changes until command-buffer playback. The native consumer contract skips Pending results, matching FindJobSystem in the locally decompiled 1.6.5f1 source.

The 33 checks cover same-pass rejection, a retained pending result preventing immediate requeue, cooldown boundaries in vanilla simulation ticks, one-time release, daily refusal limits, native in-flight paths, save/load hold restoration, disposal, live acceptance and target-weight settings, bounded target-buffer writes, and unchanged leisure/building-activity setup.

The acceptance threshold and top-K sampler algorithm are retained. The retry limit is per seeker per vanilla simulation day; after its allowance is exhausted, vanilla can accept the next result. The default cooldown is two simulation hours. Refusal state is serialized because vanilla clears Pending when loading PathInformation.

These checks do not run Unity ECS or the game. The isolated official Release build also passed Unity post-processing and Burst compilation with four existing warnings. In-game scheduling, large-city performance, save/reload during a hold, and enabling/disabling the mod still require runtime validation. The dormant ProposedJobPath prefilter has no producer in this repository and is outside this change.
