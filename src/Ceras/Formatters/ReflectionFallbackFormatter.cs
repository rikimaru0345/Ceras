namespace Ceras.Formatters
{
    using Helpers;
    using System;
    using System.Buffers;
    using System.Collections.Generic;
    using System.Linq;
    using System.Reflection;
    using System.Runtime.CompilerServices;
    using System.Runtime.InteropServices;

    /// <summary>
    /// <para>ReflectionFallbackFormatter is the "escape hatch" of Ceras.</para>
    /// <para>While the project's vision is to move towards 100% Source Generated formatters for performance and AOT compatibility, 
    /// this class remains essential for several reasons:</para>
    /// <list type="bullet">
    /// <item><description>Third-Party Types: It can handle types from external libraries that cannot be marked with [CerasSerializable].</description></item>
    /// <item><description>Private Access: Unlike generated code, it can use reflection to access private/protected state in legacy objects.</description></item>
    /// <item><description>Runtime Types: It supports types created at runtime (e.g., via Reflection.Emit or dynamic proxies) that are invisible to compile-time generators.</description></item>
    /// <item><description>Test Baseline: It serves as the "ground truth" for byte-identity verification in the test suite.</description></item>
    /// </list>
    /// <para>In performance-critical paths (like high-speed networking), users should prioritize Source Generators. 
    /// This formatter provides a slower, reflection-based fallback that "just works" for everything else.</para>
    /// </summary>
    sealed class ReflectionFallbackFormatter<T> : FormatterBase<T>
    {
        readonly CerasSerializer _ceras;
        readonly bool _isStatic;
        // The member layout this formatter writes, in the order it writes it. The array
        // is allocated in the constructor (its length is a fact about the type alone)
        // and filled by Initialize() - see the remark there for why the resolution of
        // the member formatters is not done here.
        readonly (MemberInfo member, IFormatter formatter, bool isMonomorphic)[] _members;
        // The same layout as the schema sees it, kept so Initialize() resolves exactly
        // the members the constructor sized the array for. The schema is immutable once
        // built, so holding it is holding a fact, not a dependency.
        readonly List<SchemaMember> _schemaMembers;
        // A type that declares none of the four callback attributes has no method to invoke, so all
        // four stay null; InvokeCallback checks for that before doing anything.
        readonly MethodInfo? _onBeforeSerialize, _onAfterSerialize, _onBeforeDeserialize, _onAfterDeserialize;
        readonly Func<object> _factory;

        internal ReflectionFallbackFormatter(CerasSerializer serializer, bool isStatic)
        {
            _ceras = serializer;
            _isStatic = isStatic;

            var type = typeof(T);
            BannedTypes.ThrowIfNonspecific(type);
            
            var typeConfig = _ceras.Config.GetTypeConfig(type, isStatic);
            typeConfig!.VerifyConstructionMethod();
            // Before anything is resolved for the members: a member whose type cannot be serialized
            // at all (delegate, enumerator, reflection metadata, ...) used to be dropped here and
            // come back as null. Reported first, because it is the root cause of anything that would
            // otherwise fail further down while resolving that member's formatter.
            typeConfig.VerifyNoBannedMemberShapes(isStatic);
            _factory = typeConfig.TypeConstruction.GetRefFormatterConstructor();

            // Structs with only auto-properties cannot be serialized using reflection
            // because their backing-fields are hidden and excluded by default.
            TypeConfigDefaults.CheckStructWithAutoProps(typeConfig);

            var meta = isStatic ? _ceras.GetStaticTypeMetaData(type) : _ceras.GetTypeMetaData(type);

            // PrimarySchema is null for exactly the four kinds of type this formatter cannot describe
            // member-by-member, and the distinction decides what the caller should do about it, so
            // it is named rather than left to surface as a null dereference below.
            var schema = meta.PrimarySchema ?? throw new InvalidOperationException(NoSchemaMessage(type, isStatic));

            // A `fixed` buffer is refused, with the same typed error on every path that can reach this
            // formatter — including the raw path's memory-image blit, which is declined for exactly this
            // type in ReflectionHelper.IsBlittableType so that it cannot be served here instead. Asked
            // of the *resolved* member list, so a member the payload does not contain ([Exclude],
            // [NonSerialized]) is not refused: keeping a member out of the payload is what those
            // attributes are for, and it works here as it does everywhere else. The buffer's declared
            // length exists only in the attribute, which is why no member-by-member encoding of this
            // type could write it — see FixedBufferGuard.
            var fixedBuffers = new List<(FieldInfo field, FixedBufferAttribute declared)>();
            foreach (var m in schema.Members)
                if (m.Member is FieldInfo f && FixedBufferGuard.IsFixedBuffer(f))
                    fixedBuffers.Add((f, f.GetCustomAttribute<FixedBufferAttribute>()!));

            if (fixedBuffers.Count > 0)
                throw FixedBufferGuard.Reject(type, fixedBuffers, isStatic);

            _members = new (MemberInfo member, IFormatter formatter, bool isMonomorphic)[schema.Members.Count];
            _schemaMembers = schema.Members;
            // The member formatters are deliberately NOT resolved here: see Initialize().

            _onBeforeSerialize = GetMethodByAttribute(type, typeof(OnBeforeSerializeAttribute));
            _onAfterSerialize = GetMethodByAttribute(type, typeof(OnAfterSerializeAttribute));
            _onBeforeDeserialize = GetMethodByAttribute(type, typeof(OnBeforeDeserializeAttribute));
            _onAfterDeserialize = GetMethodByAttribute(type, typeof(OnAfterDeserializeAttribute));
        }

        /// <summary>
        /// Why a type has no reflected member layout, and what to do instead. The branches are the
        /// same tests <see cref="CerasSerializer.CreatePrimarySchema(Type, bool)"/> made when it
        /// returned null, in the same order, so each message names the actual cause. Every branch is
        /// a type a member-by-member formatter cannot exist for, so the fix is always a different
        /// route to the type, never a different member configuration.
        /// </summary>
        static string NoSchemaMessage(Type type, bool isStatic)
        {
            var kind = isStatic ? "static members of " : "";
            var scoped = Ceras.Format.TypeIdentity.GetCanonicalNameOrUnknown(type);

            if (CerasSerializer.IsPrimitiveType(type))
                return $"The reflection fallback cannot build a formatter for the serialization primitive '{scoped}', because its format is defined by a built-in formatter and not by a list of members. Register a custom formatter for it, or leave it undeclared so the built-in one is used.";

            // IsAbstract() is the codebase's "abstract but not a static class" test, which is the
            // one CreatePrimarySchema used.
            if (type.IsAbstract() || type.IsInterface)
                return $"The reflection fallback cannot build a formatter for '{scoped}', because an abstract type or an interface has no {kind}member list of its own. Mark the concrete types with [CerasSerializable] so they get generated formatters, or register a custom formatter for this one.";

            // The only remaining cause: ContainsGenericParameters.
            return $"The reflection fallback cannot build a formatter for the open generic type '{scoped}', because its members are only known once the type arguments are filled in. Declare the closed form (for example '{scoped}<int>') with [CerasSerializable] or register a custom formatter for it.";
        }

        public override void Serialize(IBufferWriter<byte> writer, T value)
        {
            object? target = _isStatic ? null : value;

            InvokeCallback(_onBeforeSerialize, target);

            SerializeMembers(writer, target);

            InvokeCallback(_onAfterSerialize, target);
        }

        // target is null for a static type formatter: its members are static, and reading a static
        // member is exactly what FieldInfo.GetValue(null)/PropertyInfo.GetValue(null) are for.
        void SerializeMembers(IBufferWriter<byte> writer, object? target)
        {
            for (int i = 0; i < _members.Length; i++)
            {
                var m = _members[i];

                object? memberValue = null;
                if (m.member is FieldInfo f)
                    memberValue = f.GetValue(target);
                else if (m.member is PropertyInfo prop)
                    memberValue = prop.GetValue(target);

                try
                {
                    // A member that holds null is an ordinary value: the member's own formatter writes
                    // the null marker for it, which is why the untyped contract takes a non-null object
                    // here even though reflection hands us null.
                    m.formatter.SerializeUntyped(writer, memberValue!);
                }
                catch (Exception e)
                {
                    throw new Ceras.Exceptions.CerasException($"Error while serializing member '{m.member.Name}' of type '{typeof(T).FullName}'", e);
                }
            }
        }

        public override void Deserialize(ref SequenceReader<byte> reader, ref T value)
        {
            if (_isStatic)
            {
                InvokeCallback(_onBeforeDeserialize, null!);
                for (int i = 0; i < _members.Length; i++)
                {
                    var m = _members[i];
                    m.formatter.DeserializeUntyped(ref reader, null!, m.member);
                }
                InvokeCallback(_onAfterDeserialize, null!);
                return;
            }

            if (typeof(T).IsValueType)
            {
                // T is a value type in this branch, so boxing it always produces an instance and the
                // unbox below can never see null. The compiler cannot see that, hence the
                // null-forgiving operator on the value.
                object boxed = value!;
                InvokeCallback(_onBeforeDeserialize, boxed);

                for (int i = 0; i < _members.Length; i++)
                {
                    var m = _members[i];
                    m.formatter.DeserializeUntyped(ref reader, boxed, m.member);
                }
                value = (T)boxed;
                InvokeCallback(_onAfterDeserialize, value);
                return;
            }

            // Reference type
            if (value == null)
            {
                value = (T)_factory();
            }

            InvokeCallback(_onBeforeDeserialize, value);

            for (int i = 0; i < _members.Length; i++)
            {
                var m = _members[i];
                m.formatter.DeserializeUntyped(ref reader, value, m.member);
            }

            InvokeCallback(_onAfterDeserialize, value);
        }

        /// <summary>
        /// Resolves the formatter of every member. This is the whole reason the
        /// member formatters are not resolved in the constructor: CerasSerializer
        /// invokes this from <see cref="CerasSerializer.PrepareFormatter"/> after
        /// the formatter has been cached as its type's specific formatter (and
        /// <see cref="CerasSerializer.PrepareStaticSerializationDispatchers"/>
        /// invokes it directly, in the same position after its own construction of
        /// the static formatter), and that ordering is what makes a self- or
        /// mutually-recursive type work. A member whose type is the type being
        /// built reaches that cached formatter instead of building this one again;
        /// resolved from the constructor, which runs *before* anything is cached,
        /// the lookup re-entered construction from the top and recursed until the
        /// stack overflowed (a sealed self-typed member goes
        /// ReflectionFallbackFormatter&lt;T&gt;.ctor -&gt; GetReferenceFormatterRequired(T)
        /// -&gt; ReferenceFormatter_KnownSealedType&lt;T&gt;.ctor -&gt; GetSpecificFormatter(T)
        /// -&gt; this ctor, forever). The generated formatters resolve their member
        /// formatters the same way - after the cache write, in PrepareFormatter's
        /// injection - which is why they never had this cycle.
        /// <para>
        /// A refusal raised here is handled like one from a generated formatter's
        /// preparation: <see cref="CerasSerializer.PrepareAndCache"/> clears the
        /// cache entry on the way out and rethrows, so a build that failed leaves
        /// nothing half-published.
        /// </para>
        /// </summary>
        protected override void Initialize()
        {
            var type = typeof(T);
            for (int i = 0; i < _schemaMembers.Count; i++)
            {
                var m = _schemaMembers[i];

                // Verify static/instance match
                bool memberIsStatic = m.Member is FieldInfo fi ? fi.IsStatic : ((PropertyInfo)m.Member).GetAccessors(true)[0].IsStatic;
                if (memberIsStatic != _isStatic)
                    throw new InvalidOperationException($"Member '{m.Member.Name}' static state does not match formatter's static mode.");

                // Monomorphic members (value types, sealed classes) skip ReferenceFormatter markers in generated code.
                // We must match this behavior for byte identity.
                //
                // "Skip the marker" is not the same as "skip the reference formatter", and for a
                // *sealed reference* type it makes all the difference. The generated formatter binds
                // ReferenceFormatter_KnownSealedType<T> for such a member - no type id, but still the
                // null / new-value marker - and that is the only thing that can represent a null
                // member. The specific formatter has no such concept: given null it tries to read
                // the members off a null instance, and FieldInfo.GetValue(null) throws
                // TargetException("Non-static field requires a target"). So a null sealed member
                // could not be serialized at all, and a non-null one was written without the marker
                // the reader expects.
                //
                // For a value type the two are the same object anyway: GetReferenceFormatter
                // delegates straight to GetSpecificFormatter when the type is a value type, so the
                // value-type branch below is not a shortcut, it is the identical formatter.
                _ceras.PushContext(type, m.Member);
                try
                {
                    var formatter = m.IsMonomorphic && m.MemberType.IsValueType
                        ? _ceras.GetSpecificFormatter(m.MemberType)
                        : _ceras.GetReferenceFormatterRequired(m.MemberType);
                    _members[i] = (m.Member, formatter, m.IsMonomorphic);
                }
                finally
                {
                    _ceras.PopContext();
                }
            }
        }

        internal override void DeserializeToMember(ref SequenceReader<byte> reader, object container, MemberInfo member)
        {
            T value = default!;

            if (member is FieldInfo f)
            {
                var existing = f.GetValue(container);
                if (existing is T t) value = t;
                Deserialize(ref reader, ref value);
                f.SetValue(container, value);
            }
            else if (member is PropertyInfo p)
            {
                var existing = p.GetValue(container);
                if (existing is T t) value = t;
                Deserialize(ref reader, ref value);
                p.SetValue(container, value);
            }
        }

        // Created on first use, hence the null until then.
        object[]? _callbackArgs;

        // The target is the instance the callback runs against, or null for a static type formatter
        // (where the only thing InvokeCallback can be called with is the static method itself).
        void InvokeCallback(MethodInfo? method, object? target)
        {
            if (method == null) return;

            if (method.GetParameters().Length == 0)
            {
                method.Invoke(target, null);
            }
            else
            {
                var args = _callbackArgs ??= new object[] { _ceras };
                method.Invoke(target, args);
            }
        }

        static MethodInfo? GetMethodByAttribute(Type objectType, Type attributeType)
        {
            return objectType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                .FirstOrDefault(m => m.GetCustomAttribute(attributeType) != null);
        }
    }
}
