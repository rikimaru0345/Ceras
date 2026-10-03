# Formatter preparation rollback verification

## Result

Integrated into `ceras-v6` at `7057dd1` with the shared-emitter extraction and prior review fixes. Independent combined verification: solution build and Release benchmark build succeed, **2252/2252 tests pass**, and **13/13 benchmark self-checks pass**.

## Defects and fixes

Publishing a specific formatter before preparing dependencies is required to resolve recursive types. Previously a refusal cleared only that specific formatter, leaving recursive wrappers, completed dependents, typed slots and injected fields holding an unfinished formatter. The first operation correctly refused; retries could throw `NullReferenceException` or write through an abandoned formatter.

Scoped nested preparation journals now restore the formatter-cache writes made during a failed preparation, including specific/reference metadata, static dispatchers, typed slots, formatter injections, collection-resolver entries and reference dispatcher entries. Nested successful preparations remain journaled until the enclosing preparation succeeds. Cleanup preserves the original refusal.

Combined-tree review found an additional interaction with the reference-performance work: removing a dispatcher dictionary entry did not clear its `_selfEntry` fast cache. A custom resolver factory can capture the serializer and invoke nested public serialization from `Initialize`, creating such an entry before a later dependency refuses. The integrated fix clears the matching self cache too; pure type-ban verdicts remain cached.

## Regression evidence

- Original recursion fix: baseline tests caused a stack overflow; publishing before dependency preparation resolves the cycle.
- Eight rollback tests on pristine `85a0757`: seven fail before the rollback change; one is an unchanged healthy-serializer/byte-identity guard. Afterward all eight pass. The isolated full suite passes **2181 tests** after deleting the redundant parent probe (the earlier 2182 count included it).
- Disabling formatter-injection rollback causes two tests to fail with injection conflicts instead of the original refusal.
- Two preparation-reentrancy tests fail on the combined tree before clearing `_selfEntry`; retries unexpectedly succeed. After the fix both pass.
- Hook isolation: disabling self-cache clearing fails the self-cache test; disabling dispatcher dictionary removal fails both reentrancy tests; disabling typed-slot rollback fails the polymorphic/typed-slot test. These hooks are reachable through public custom-formatter APIs.
- Collection cache rollback is implemented, but its dedicated test does not isolate that hook: current collection formatters re-resolve their injected dependencies on retry, masking a retained resolver entry. No stronger coverage is claimed.
- New generated fixtures use a dedicated context rather than changing existing test manifests.

## Scope and cost

Only Ceras-owned formatter publications and formatter injections are restored. Serializer/config/limits/registry injections remain, because `Initialize` precedes injection on retries. Arbitrary caller-owned mutations and external resolver caches are not transactional. Type configuration, deterministic metadata/primary schema and Robust schema-registry state are outside this journal. Constructor-time leaf-service preparation is also outside it; a failure aborts serializer construction.

Two reentrancy regressions exercise Fast serialization; Robust and deserialization reentrancy are not separately covered. This is not a claim of general atomicity for arbitrary user code.

Worker before/after quick measurements (shared machine, informational): no allocation change in sampled warm operations; +16 B per serializer and approximately +3.7–4.0 KB on a 343–347 KB cold Robust setup, about 1%. Successful preparations pay the undo-record allocations too. Timing differences were within machine noise.

## Evidence locations

Durable takeover notes and full worker logs/reports remain under the locally excluded `.dsh-worktrees/` directory. Final combined logs are under `.dsh-worktrees/reviewed-integration/.dsh-verification/final-*-02.log`. Implementation commits include `1ca639e`, `a30c861`, `e346423` and `95d3f16`; integration uses the reviewed/cherry-picked equivalents where appropriate. No network-preset implementation was merged; that work remains parked per owner instruction.
