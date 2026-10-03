# DSH fallback cleanup — report

Worktree: `/home/riki/github/Ceras/.dsh-worktrees/fallback-cleanup`
Branch: `agents/dsh-fallback-cleanup`, created at `agents/fallback-recursion` `85a0757`
Parent session: `session-4720e153-762e-4f53-8b72-68d1b84c698b`

## Status

- [x] Read conventions, read the defect probe, read the prior fix.
- [x] Reproduce the proven defect (`NullReferenceException` on the second `Serialize`).
- [x] Root-cause the whole dependency graph, not just the root entry.
- [x] Fix: a scoped preparation transaction (undo journal) in `CerasSerializer`.
- [x] Tests: 8 new, fail-before / pass-after recorded below.
- [x] `dotnet build` + full `dotnet test tests/Ceras.Test` (2182 passed, 0 failed).
- [x] Benchmarks: `dotnet build samples/Ceras.Benchmarks -c Release` OK, `--self-check` 13/13 PASS,
      `--roadmap-quick` measured before/after/after (below).
- [x] Commit.

## The defect

`CerasSerializer.PrepareAndCache` publishes a type's specific formatter **before** preparing it.
That order is load-bearing — it is the only order in which a type cycle resolves (a self-typed
member must reach the formatter being prepared) and it is what `85a0757` built on. The cost is
that everything published *while that preparation is in flight* is published by a formatter that
may still fail, and `PrepareAndCache` took back exactly one cell: `TypeMetaData.SpecificFormatter`
for the type whose preparation threw.

Measured on the probe (pristine `85a0757` runtime):

```
Serialize(new RecursiveRefused())  #1 -> BannedTypeException            (the refusal, correct)
Serialize(new RecursiveRefused())  #2 -> NullReferenceException         (in SerializeMembers)
```

What is still cached after #1, and reachable:

| Published while the root's preparation is in flight | Captures |
|---|---|
| `TypeMetaData.ReferenceFormatter` (the `ReferenceFormatter_KnownSealedType` built for a self-typed member; its **constructor** takes the specific formatter) | the abandoned root formatter |
| the specific + reference formatters of every member type that finished first | the abandoned root formatter, one level down, through a *completed* formatter |
| `TypeMetaData.StaticSerialize`/`StaticDeserialize` (the static door publishes no rollback at all) | whatever member resolution cached |
| `GetFormatter<T>`'s per-closed-type slot | the same reference formatter |
| the injected fields of a formatter the caller owns (`TypeConfig.CustomFormatter` is the same instance on every attempt) | a formatter the retry will resolve differently |
| `CollectionFormatterResolver`'s own instance cache | an array/collection formatter that took its element formatter in its constructor |
| `ReferenceFormatter<T>`'s dispatcher cache | its specific formatter |

Attempt #2 then takes a cached reference formatter, follows it into the abandoned formatter, and
dies on a member array entry or an injected field that was never filled. A `NullReferenceException`
is not a refusal: it names no member, no type, no configuration.

## The fix

`PrepareAndCache` (and `PrepareStaticSerializationDispatchers`, the second construction site) is now
a **transaction**: `BeginFormatterPreparation()` / `RollbackFormatterPreparation(mark)` /
`EndFormatterPreparation()`, with one `Record*` helper at every cell a preparation writes.
`FormatterCacheWrite` enumerates them; `FormatterCacheUndo` puts each back.

Properties:

- **Scoped** — nothing is recorded outside a preparation, so the per-object write path is untouched.
  Each `Record*` helper tests `_preparationDepth` *before* it builds a record (a record is a heap
  object; allocating one outside a transaction to throw it away would tax the steady state).
- **Restore, not clear** — a record keeps what the cell held. For the injected fields the value is
  always null (SafeInject only writes an empty field); for a resolver or user memoized instance that
  is the whole point.
- **Nested** — preparation prepares other formatters; a nested failure unwinds only its own writes,
  and the enclosing one unwinds the rest.
- **Cannot mask the refusal** — the rollback runs inside the `catch`, so it is wrapped per record:
  one restore that fails must not replace a refusal naming the member and the type with an
  exception about bookkeeping.

Only *formatter* injections are rolled back. The serializer, config, size limits and schema
registry are the same objects on every attempt, and `PrepareFormatter` invokes `Initialize`
**before** it injects — so taking them back breaks the retry outright (a formatter whose `Initialize`
uses its `CerasSerializer` field would run against null). Taking back a *formatter* field is the
opposite case: the entry it came from is gone, so the retry resolves a new instance, and leaving the
old one there would make `SafeInject` report `Injection conflict` instead of the refusal.

### Deliberately not covered (and why)

- **Mutations a formatter made to itself outside these hooks** (a user's `Initialize` writing its own
  state, a constructor capturing a formatter into a field Ceras never injects). Ceras restores the
  fields *it* injected; it does not attempt to undo a caller's own object graph. This is a
  limitation of the contract, not an oversight: those instances are reachable only through a cell
  this transaction publishes (except a resolver's own cache, which is recorded), so the transaction
  takes them out of reach; what survives is at worst a formatter that cannot finish, and the next
  operation fails on it rather than writing something wrong.
- **`TypeConfig` state and the robust `SchemaRegistry`** (`ReconcileAtSelection` records an opaque
  selection during selection). Not rolled back: a failed selection leaves the save refused, so no
  bytes are written and the next save is refused the same way. Flagged here rather than changed.
- **`PrimitiveResolver` / `StandardFormatterResolver` tables** — filled when the serializer (or a
  static initializer) is constructed, before any formatter is, holding leaf formatters.

## Evidence

### Fail-before (pristine `85a0757` runtime, new tests compiled and run)

```
Failed A_Refused_Recursive_Preparation_Refuses_On_Every_Attempt            Expected BannedTypeException, Actual NullReferenceException
Failed A_Dependent_Formatter_That_Captured_The_Abandoned_Root_...          Expected BannedTypeException, Actual NullReferenceException
Failed A_Mutually_Recursive_Pair_Whose_Resolution_Refuses_...              Expected BannedTypeException, Actual NullReferenceException
Failed A_Collection_Formatter_Published_During_A_Refused_Preparation_...   Expected BannedTypeException, Actual NullReferenceException
Failed A_Generated_Formatter_Whose_Preparation_Refuses_...                 Expected BannedTypeException, Actual NullReferenceException
Failed A_Custom_Formatter_That_Refused_Is_Prepared_Again_...               Assert.Null() Failure: Value is not null (a ReferenceFormatter_KnownSealedType the failed attempt had injected)
Failed The_Static_Door_Rolls_Back_The_Same_Way                             Assert.Throws() Failure: No exception was thrown  (the 2nd SerializeStatic wrote bytes through the abandoned formatter)
Failed DshFallbackCacheProbeTests (parent's probe)                          Expected BannedTypeException, Actual NullReferenceException
Passed A_Refusal_Leaves_The_Serializer_Usable_And_The_Bytes_Unchanged      <- guard, not a reproducer; see below
```

### Pass-after

`FailedPreparationRollbackTests` 8/8, parent's probe 1/1, `ReflectionFallbackRecursionTests` (the
prior fix's 8) all pass; full suite **2182 passed, 0 failed**.

### Which test isolates which hook

Measured by disabling one `Record*` helper at a time (reverted afterwards):

| Disabled | Result |
|---|---|
| injected-field rollback | `A_Custom_Formatter_That_Refused_...` and `A_Generated_Formatter_...` FAIL — `InvalidOperationException: Injection conflict` wrapped in `TargetInvocationException`, replacing the refusal. **Required.** |
| resolver instance-cache rollback | no test changes. See the note in the test: `PrepareFormatter` resolves an injected formatter field again on every preparation, so a retained array formatter's stale element formatter is shadowed and the refusal is re-raised before it could be used. The entry is still taken back so the invariant is true of *every* formatter cache, not most. |
| dispatcher-entry rollback | no test changes. `GetOrCreateEntry` is only called by a write or a read, never by a preparation, so no test can build one in flight. Kept for the same invariant reason; the interface exists only to serve the rollback. |

### Guard tests (pass before and after; they pin what the fix must not break)

- `A_Refusal_Leaves_The_Serializer_Usable_And_The_Bytes_Unchanged` — bytes identical before/after a
  refusal; a type whose preparation *completed* during the failed one round-trips and produces the
  same bytes as a serializer that never refused.
- `A_Custom_Formatter_That_Refused_...`'s second half, and the "an array that has nothing to do with
  the refused graph" assertion.

## Perf

`--self-check`: 13/13 PASS with the fix.

`--roadmap-quick`, same machine, same session, back-to-back (before = pristine `85a0757` runtime,
after #1 and #2 = with the fix). The machine is shared with other agents, so read the spread:

| row | before | after #1 | after #2 |
|---|---|---|---|
| Cold build robust serializer | 0.24605 ms / 77 772 B | 0.24373 / 77 788 | 0.23875 / 77 788 |
| Cold build fast serializer | 0.19358 ms / 65 235 B | 0.19626 / 65 251 | 0.19129 / 65 251 |
| Cold first Save (Seal/Bake) | 0.69462 ms / 343 306 B | 0.71199 / 347 007 | 0.69444 / 347 008 |
| Game: new serializer + Save | 0.65216 ms / 343 088 B | 0.68542 / 346 755 | 0.66765 / 347 128 |
| Save int[256] | 0.00972 ms / 4 368 B | 0.00992 / 4 368 | 0.00977 / 4 368 |
| Network encode pooled 1 field | 0.00009 ms / 0 B | 0.00009 / 0 | 0.00009 / 0 |

- **Warm path: unchanged, as designed.** No new branch, field read or allocation on the per-object
  write path; the two added members (`_preparationDepth`, a `List` that is null until the first
  preparation) are touched only while a formatter is being built.
- **Cold path: +16 B per serializer and +3.7-4.0 KB on a 343-347 KB cold build (~1%).** That is one
  `FormatterCacheUndo` per recorded write, which a struct would not remove (its 80 bytes per record
  would sit in the list's array, which the serializer then retains for life rather than collecting).
  Times overlap the noise floor on every row; the allocation delta is the only systematic part.

## Open questions / concerns

1. **The probe file.** `tests/Ceras.Test/Tests/DshFallbackCacheProbeTests.cs` (created by the parent,
   untracked, "takeover verification probe only") is now redundant: its exact shape is
   `A_Refused_Recursive_Preparation_Refuses_On_Every_Attempt` in the new file. I recommend deleting
   it in the commit rather than carrying two copies of one assertion; say the word and I keep it.
2. **Robust `SchemaRegistry`** is not rolled back (above). No observed failure, but it is the one
   piece of per-serializer state a refused selection can still change.
3. Merge note: this branch is at `85a0757` + two commits. Parent's integration (`a785579`) is
   separate; the three touched files are `CerasSerializer.cs`, `ReferenceFormatter.cs` and
   `CollectionFormatterResolver.cs`.
