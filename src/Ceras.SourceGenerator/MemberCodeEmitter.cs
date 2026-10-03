using System.Collections.Generic;
using System.Text;
using Microsoft.CodeAnalysis;
using static Ceras.SourceGenerator.TypeHelpers;

namespace Ceras.SourceGenerator
{
    /// <summary>
    /// The one implementation of the Serialize and Deserialize bodies that both emitters write.
    /// <para>
    /// <see cref="RobustCodeEmitter"/> serves a non-generic or open type;
    /// <see cref="GenericFormatterEmitter"/> serves a closed generic through one open template. Each
    /// used to emit its own copy of the same statements, and the copies had already drifted apart
    /// once (struct-member seeding, a25f64e) — twice, counting the constructor-parameter rule that
    /// is now <see cref="MemberExplorer.FindMemberForParameter"/>. Anything emitted from here is
    /// emitted once, so it cannot drift again.
    /// </para>
    /// <para>
    /// The two emitters differ in exactly one input: which type symbol the body is written against.
    /// The generic emitter writes an open template, so its symbol is the type <em>definition</em>
    /// (<c>Box&lt;T&gt;</c>), while the robust emitter writes the concrete type it was handed
    /// (<c>Box&lt;int&gt;</c>). That symbol supplies the type's fully qualified name and whether it
    /// is a reference type — the two things the bodies branch on — and nothing else. Passing it in
    /// is the whole of the parameterization.
    /// </para>
    /// <para>
    /// Callers own everything around these bodies: the class header, the formatter fields (whose
    /// declared type differs, see the two emitters), the schema descriptor (which the generic
    /// emitter puts on the per-closed subclass, since a schema must describe the closure), and the
    /// enum fast path (an enum is never generic, so only the robust emitter has one).
    /// </para>
    /// </summary>
    internal static class MemberCodeEmitter
    {
        /// <summary>
        /// The body of a generated <c>Serialize</c>: the callbacks bracketing the member writes, and
        /// the writes themselves.
        /// </summary>
        public static void EmitSerializeBody(
            StringBuilder sb,
            AccessorEmitter accessors,
            List<SerializedMember> members,
            CallbackInfo? beforeSerialize,
            CallbackInfo? afterSerialize)
        {
            // [OnBeforeSerialize] runs before the first member is read, so whatever it writes into the
            // object is what ends up in the stream; [OnAfterSerialize] runs after the last member has
            // been written, so it can observe (or finish) the state the writer just captured. This
            // matches the reflection fallback's Serialize, which brackets the same member loop.
            if (beforeSerialize != null)
                sb.AppendLine($"            {accessors.CallbackCallExpression(beforeSerialize, "value", RobustCodeEmitter.CallbackArgument(beforeSerialize, "_ceras"))};");

            BatchedMemberEmitter.EmitWrites(
                sb,
                members,
                m => accessors.MemberReadExpression(m, "value"),
                m => MakeFormatterFieldName(m.Type),
                "            ");

            if (afterSerialize != null)
                sb.AppendLine($"            {accessors.CallbackCallExpression(afterSerialize, "value", RobustCodeEmitter.CallbackArgument(afterSerialize, "_ceras"))};");
        }
    }
}