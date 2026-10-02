using System;
using System.Collections.Generic;
using Xunit;
using Ceras;
using Ceras.Generated;

// A struct member of a class is where the reuse contract has to reach one level deeper than
// "seed the local from the member": the struct's own formatter seeds *its* reference fields from
// that local, so a local seeded with `default` throws away the references the caller already holds.
// Both emitters write that seed, and both readers have to agree about it, so every test here runs
// the generated reader and the migration interpreter over identical bytes.
// The context is named on purpose: an unscoped CerasKnownType joins *every* context in the
// compilation, and adding a type to another context's manifest moves the type ids (and so the
// fingerprint) of a context that has pinned bytes.
[assembly: CerasKnownType<Ceras.Test.StructMemberReuse.GenericHolder<int>>("Tests")]

namespace Ceras.Test.StructMemberReuse
{
    [CerasContext("Tests")]
    [CerasSerializable]
    public struct StructWithList
    {
        public List<int> Items;
        public string Name;
    }

    // Non-generic holder: emitted by RobustCodeEmitter.
    [CerasContext("Tests")]
    [CerasSerializable]
    public class PlainHolder
    {
        public StructWithList Value;
    }

    // Generic holder: emitted by GenericFormatterEmitter, whose open member type is a bare `T`.
    [CerasContext("Tests")]
    [CerasSerializable]
    public class GenericHolder<T>
    {
        public StructWithList Value;
        public T Extra;
    }

    public class StructMemberReuseTests : TestBase
    {
        static CerasRobustSerializer Generated() => new CerasRobustSerializer(c => c.UseGeneratedFormatters("Tests"));

        /// <summary>
        /// Runs the same assertion on both readers, each against its own existing instance.
        /// </summary>
        static void LoadBoth<T>(byte[] bytes, Func<(T existing, List<int> keep)> makeExisting, Action<T, List<int>> assert)
            where T : class
        {
            var (generated, generatedKeep) = makeExisting();
            Generated().Load(ref generated, bytes, 1);
            assert(generated, generatedKeep);

            var (interpreter, interpreterKeep) = makeExisting();
            Generated().Load(ref interpreter, SlowPath(bytes), 1);
            assert(interpreter, interpreterKeep);
        }

        [Fact]
        public void StructMemberList_IsReusedInPlace_OnBothReaders()
        {
            var bytes = Generated().Save(
                new PlainHolder { Value = new StructWithList { Items = new List<int> { 1, 2 }, Name = "saved" } }, 1);

            LoadBoth(bytes,
                () =>
                {
                    var keep = new List<int> { 9 };
                    return (new PlainHolder { Value = new StructWithList { Items = keep, Name = "stale" } }, keep);
                },
                (loaded, keep) =>
                {
                    Assert.Same(keep, loaded.Value.Items);
                    Assert.Equal(new[] { 1, 2 }, loaded.Value.Items);
                    Assert.Equal("saved", loaded.Value.Name);
                });
        }

        [Fact]
        public void StructMemberList_IsReusedInPlace_ThroughAGenericHolder_OnBothReaders()
        {
            var bytes = Generated().Save(
                new GenericHolder<int> { Value = new StructWithList { Items = new List<int> { 1, 2 }, Name = "saved" }, Extra = 7 }, 1);

            LoadBoth(bytes,
                () =>
                {
                    var keep = new List<int> { 9 };
                    return (new GenericHolder<int> { Value = new StructWithList { Items = keep, Name = "stale" }, Extra = 0 }, keep);
                },
                (loaded, keep) =>
                {
                    Assert.Same(keep, loaded.Value.Items);
                    Assert.Equal(new[] { 1, 2 }, loaded.Value.Items);
                    Assert.Equal("saved", loaded.Value.Name);
                    Assert.Equal(7, loaded.Extra);
                });
        }

        /// <summary>
        /// A struct member with no existing instance behind it still round-trips: the seed must be a
        /// reuse of whatever is there, never a source of values of its own.
        /// </summary>
        [Fact]
        public void StructMemberList_FromNullExisting_IsPopulated_OnBothReaders()
        {
            var bytes = Generated().Save(
                new PlainHolder { Value = new StructWithList { Items = new List<int> { 1, 2 }, Name = "saved" } }, 1);

            var generated = new PlainHolder();
            Generated().Load(ref generated, bytes, 1);
            Assert.Equal(new[] { 1, 2 }, generated.Value.Items);
            Assert.Equal("saved", generated.Value.Name);

            var interpreter = new PlainHolder();
            Generated().Load(ref interpreter, SlowPath(bytes), 1);
            Assert.Equal(new[] { 1, 2 }, interpreter.Value.Items);
            Assert.Equal("saved", interpreter.Value.Name);
        }
    }
}