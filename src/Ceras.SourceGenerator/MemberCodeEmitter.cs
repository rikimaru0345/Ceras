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

        /// <summary>
        /// The front half of a generated <c>Deserialize</c>: creating the instance when there is
        /// none, running <c>[OnBeforeDeserialize]</c>, and reading every member into a local.
        /// <para>
        /// <paramref name="subject"/> is the symbol the body names — the concrete type for the
        /// robust emitter, the type <em>definition</em> for the generic one. It supplies the fully
        /// qualified name and whether the type is a reference type, which is what decides the
        /// fresh-instance block.
        /// </para>
        /// </summary>
        public static void EmitDeserializePrologue(
            StringBuilder sb,
            AccessorEmitter accessors,
            INamedTypeSymbol subject,
            List<SerializedMember> members,
            IMethodSymbol? bestCtor,
            CallbackInfo? onBefore)
        {
            string subjectFqn = subject.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

            if (subject.IsReferenceType)
            {
                sb.AppendLine("                bool __ceras_fresh = _ceras.ConsumeCurrentObjectFresh();");
                sb.AppendLine("                if (value == null)");
                sb.AppendLine("                {");
                if (accessors.CtorIsDirectNew)
                {
                    // Accessible parameterless constructor: ordinary allocation is enough.
                    // Nothing can reference the instance before it is constructed, so we register after.
                    sb.AppendLine($"                    value = new {subjectFqn}();");
                }
                else
                {
                    // Allocate uninitialized so the instance can be registered before the constructor runs.
                    // This preserves identity for cyclic graphs whose constructor parameters reference
                    // the object currently being built.
                    sb.AppendLine($"                    value = ({subjectFqn})global::System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof({subjectFqn}));");
                }
                sb.AppendLine("                    __ceras_fresh = true;");
                sb.AppendLine("                    _ceras.SetCurrentObject(value);");

                if (accessors.CtorNeedsAccessor && bestCtor != null && bestCtor.Parameters.Length == 0)
                {
                    // Inaccessible parameterless constructor: invoke it through the accessor.
                    sb.AppendLine($"                    {accessors.CtorCallTarget}__ceras_ctor(value);");
                }
                sb.AppendLine("                }");
            }

            if (onBefore != null)
                sb.AppendLine($"                {accessors.CallbackCallExpression(onBefore, "value", RobustCodeEmitter.CallbackArgument(onBefore, "_ceras"))};");

            foreach (var m in members)
            {
                string fieldName = MakeFormatterFieldName(m.Type);
                string memberTypeFqn = m.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                string localName = "l_" + SanitizeIdentifier(m.Name);

                if (IsFastPrimitive(m.Type))
                {
                    sb.AppendLine($"                {memberTypeFqn} {localName} = default;");
                    sb.AppendLine($"                {localName} = {RobustCodeEmitter.GetPrimitiveReadExpression(m.Type, "reader")};");
                }
                else
                {
                    // Seed the local from the existing member value so that Load(ref existing) and
                    // field-initialized containers are populated in place instead of being replaced.
                    // This mirrors ReferenceFormatter.DeserializeUntyped and the confirmed reuse
                    // contract (see ConstructionReuseContractTests): reuse iff non-null and exact stored
                    // type; collections
                    // clear+refill; arrays reuse only on exact length; null sets null; aliases resolve
                    // through the object cache. Members that cannot be read start from default.
                    //
                    // This must NOT be gated on m.Type.IsReferenceType: a *value-type* member holds
                    // references of its own, and its formatter seeds those from the local it was
                    // handed — so `default` here silently discards the List/array the caller's struct
                    // already holds and allocates a fresh one instead. Seeding is harmless for the
                    // members that overwrite the local wholesale; the ones that only overwrite their
                    // reference fields are exactly the ones that need it.
                    //
                    // The generic emitter has the same rule for two further reasons: for an open type
                    // parameter T IsReferenceType is always false, so a closed reference-type
                    // instantiation would hand `default` to the injected ReferenceFormatter<T> and
                    // allocate a fresh object, violating the reuse contract; and a struct's own
                    // formatter seeds its reference fields from the local it is handed, so `default`
                    // would discard the references the caller's struct already holds. Members whose
                    // formatter overwrites the local are unaffected by the extra copy.
                    string initial = MemberExplorer.CanReadMember(m)
                        ? accessors.MemberReadExpression(m, "value")
                        : "default";
                    sb.AppendLine($"                {memberTypeFqn} {localName} = {initial};");
                    sb.AppendLine($"                {fieldName}.Deserialize(ref reader, ref {localName});");
                }
            }
        }
    }
}