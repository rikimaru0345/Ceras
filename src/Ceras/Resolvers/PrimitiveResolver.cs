namespace Ceras.Resolvers
{
    using Formatters;
    using System;
    using System.Collections.Generic;
    using System.Diagnostics.CodeAnalysis;
    using System.Runtime.CompilerServices;

    /// <summary>
    /// A really really boring resolver that produces formatters for all the "primitives" like bool, int, float, double, ... 
    /// </summary>
    public sealed class PrimitiveResolver : IFormatterResolver
    {
        /// <summary>
        /// Both enum formatters below are constructed with no arguments, so the parameterless
        /// constructor is the whole set <c>Instantiator.Create</c> can bind. They are otherwise
        /// ordinary <c>FormatterBase&lt;T&gt;</c> subclasses reached through the non-generic
        /// <c>IFormatter</c>, so their own <c>Serialize</c>/<c>Deserialize</c> need no statement here.
        /// </summary>
        const DynamicallyAccessedMemberTypes ParameterlessConstructors =
            DynamicallyAccessedMemberTypes.PublicParameterlessConstructor | DynamicallyAccessedMemberTypes.NonPublicConstructors;

        static Dictionary<Type, IFormatter> _primitiveFormatters = new Dictionary<Type, IFormatter>
        {
            [typeof(bool)] = new BoolFormatter(),

            [typeof(byte)] = new ByteFormatter(),
            [typeof(sbyte)] = new SByteFormatter(),

            [typeof(char)] = new CharFormatter(),

            [typeof(Int16)] = new Int16Formatter(),
            [typeof(UInt16)] = new UInt16Formatter(),

            [typeof(Int32)] = new Int32Formatter(),
            [typeof(UInt32)] = new UInt32Formatter(),

            [typeof(Int64)] = new Int64Formatter(),
            [typeof(UInt64)] = new UInt64Formatter(),

            [typeof(float)] = new FloatFormatter(),
            [typeof(double)] = new DoubleFormatter(),
            [typeof(decimal)] = new DecimalFormatter(),

            [typeof(IntPtr)] = new IntPtrFormatter(),
            [typeof(UIntPtr)] = new UIntPtrFormatter(),
        };

        readonly CerasSerializer _ceras;



        internal PrimitiveResolver(CerasSerializer ceras)
        {
            _ceras = ceras;
        }

        /// <summary>
        /// The two enum formatters are the only types this resolver closes over a runtime
        /// <see cref="Type"/>, and nothing in a compilation names them - an enum member reaches
        /// Ceras as a closed <c>EnumFormatter&lt;TEnum&gt;</c> that nothing statically mentions, so the
        /// closed type exists only as a <c>MakeGenericType</c> result. That is also why the
        /// requirement cannot be written on <paramref name="type"/>: <see
        /// cref="DynamicallyAccessedMembersAttribute"/> describes the members of a type the trimmer
        /// can see, and a dependency on the open definition is the one form that covers every closed
        /// construction, including an enum type that only appears in a payload.
        /// <para>
        /// <see cref="ReinterpretFormatter{T}"/> is the second of the two, and it is stated here as
        /// well as nowhere else: <c>Resolvers/ReinterpretFormatterResolver.cs</c> closes the same
        /// definition, and one dependency on the definition already covers every closed construction
        /// of it, so the two sites cannot disagree about what has to survive.
        /// </para>
        /// </summary>
        [DynamicDependency(ParameterlessConstructors, typeof(EnumFormatter<>))]
        [DynamicDependency(ParameterlessConstructors, typeof(ReinterpretFormatter<>))]
        public IFormatter? GetFormatter(Type type)
        {
            if (_primitiveFormatters.TryGetValue(type, out var f))
                return f;

            if (type.IsEnum)
            {
                if (_ceras.Config is CerasRobustConfig)
                    return (IFormatter)Ceras.Helpers.Instantiator.Create(typeof(EnumFormatter<>).MakeGenericType(type));

                return (IFormatter)Ceras.Helpers.Instantiator.Create(typeof(ReinterpretFormatter<>).MakeGenericType(type));
            }

            return null;
        }

        /// <summary>
        /// Writes an enum as its underlying type's own fixed-width value.
        /// <para>
        /// The underlying type cannot change for a closed <typeparamref name="T"/>, so it is resolved
        /// once here and the per-value work is a <c>switch</c> on a small integer rather than a call to
        /// <see cref="Enum.GetUnderlyingType(Type)"/> and a walk down eight <c>==</c> comparisons, for
        /// every value serialized. That reflection call was the whole of the old per-value cost.
        /// </para>
        /// <para>
        /// The value is reinterpreted with <see cref="Unsafe.As{TFrom, TTo}(ref TFrom)"/> rather than
        /// unboxed through <c>(object)</c>. Reinterpreting is exact here because the arm selected is
        /// the one whose type <em>is</em> the underlying type: the widths match by construction and
        /// every narrowing the old casts did (<c>(short)(ushort)</c>, <c>(byte)(sbyte)</c>) was already
        /// bit-preserving, which is what keeps the bytes unchanged.
        /// </para>
        /// </summary>
        class EnumFormatter<T> : FormatterBase<T> where T : struct
        {
            /// <summary>
            /// The eight integral encodings, as small integers so the branch below is a jump table. An
            /// enum cannot declare any other underlying type, which is what makes the <c>default</c> arm
            /// unreachable; it is a throw rather than silence because a value that reached it would be
            /// written as nothing at all, and the reader would then desynchronize.
            /// </summary>
            enum Underlying
            {
                Int32, UInt32, Int64, UInt64, Int16, UInt16, Byte, SByte,
            }

            static readonly Underlying s_underlying = ResolveUnderlyingType();

            static Underlying ResolveUnderlyingType()
            {
                var underlying = Enum.GetUnderlyingType(typeof(T));
                if (underlying == typeof(int)) return Underlying.Int32;
                if (underlying == typeof(uint)) return Underlying.UInt32;
                if (underlying == typeof(long)) return Underlying.Int64;
                if (underlying == typeof(ulong)) return Underlying.UInt64;
                if (underlying == typeof(short)) return Underlying.Int16;
                if (underlying == typeof(ushort)) return Underlying.UInt16;
                if (underlying == typeof(byte)) return Underlying.Byte;
                if (underlying == typeof(sbyte)) return Underlying.SByte;

                throw new InvalidOperationException(
                    $"'{typeof(T)}' has the underlying type '{underlying}', which Ceras has no enum encoding for. " +
                    "An enum can only be declared over one of the eight integral types; this formatter was closed over a type that is not one.");
            }

            public override void Serialize(global::System.Buffers.IBufferWriter<byte> writer, T value)
            {
                switch (s_underlying)
                {
                    // The unsigned 32/16-bit cases reuse the signed writer on purpose: the wire encoding
                    // is the underlying type's *width* and byte order, and SerializerBinary's signed and
                    // unsigned writers differ only in the signedness of the value they interpret, so the
                    // bytes are the same. ulong likewise goes out as WriteInt64Fixed of the same 8 bits.
                    case Underlying.Int32: SerializerBinary.WriteInt32Fixed(writer, Unsafe.As<T, int>(ref value)); break;
                    case Underlying.UInt32: SerializerBinary.WriteUInt32Fixed(writer, Unsafe.As<T, uint>(ref value)); break;
                    case Underlying.Int64: SerializerBinary.WriteInt64Fixed(writer, Unsafe.As<T, long>(ref value)); break;
                    case Underlying.UInt64: SerializerBinary.WriteInt64Fixed(writer, Unsafe.As<T, long>(ref value)); break;
                    case Underlying.Int16: SerializerBinary.WriteInt16Fixed(writer, Unsafe.As<T, short>(ref value)); break;
                    case Underlying.UInt16: SerializerBinary.WriteInt16Fixed(writer, Unsafe.As<T, short>(ref value)); break;
                    case Underlying.Byte: SerializerBinary.WriteByte(writer, Unsafe.As<T, byte>(ref value)); break;
                    case Underlying.SByte: SerializerBinary.WriteByte(writer, (byte)Unsafe.As<T, sbyte>(ref value)); break;
                    default: throw new InvalidOperationException("Unreachable: the underlying type was resolved in the static initializer.");
                }
            }

            public override void Deserialize(ref global::System.Buffers.SequenceReader<byte> reader, ref T value)
            {
                switch (s_underlying)
                {
                    case Underlying.Int32:
                    {
                        int v = SerializerBinary.ReadInt32Fixed(ref reader);
                        value = Unsafe.As<int, T>(ref v);
                        break;
                    }
                    case Underlying.UInt32:
                    {
                        uint v = SerializerBinary.ReadUInt32Fixed(ref reader);
                        value = Unsafe.As<uint, T>(ref v);
                        break;
                    }
                    case Underlying.Int64:
                    {
                        long v = SerializerBinary.ReadInt64Fixed(ref reader);
                        value = Unsafe.As<long, T>(ref v);
                        break;
                    }
                    case Underlying.UInt64:
                    {
                        // Read as the signed 64-bit value it was written as and reinterpret the bits, so
                        // a value above long.MaxValue comes back with its high bit still set.
                        long v = SerializerBinary.ReadInt64Fixed(ref reader);
                        value = Unsafe.As<long, T>(ref v);
                        break;
                    }
                    case Underlying.Int16:
                    {
                        short v = SerializerBinary.ReadInt16Fixed(ref reader);
                        value = Unsafe.As<short, T>(ref v);
                        break;
                    }
                    case Underlying.UInt16:
                    {
                        short v = SerializerBinary.ReadInt16Fixed(ref reader);
                        value = Unsafe.As<short, T>(ref v);
                        break;
                    }
                    case Underlying.Byte:
                    {
                        byte v = SerializerBinary.ReadByte(ref reader);
                        value = Unsafe.As<byte, T>(ref v);
                        break;
                    }
                    case Underlying.SByte:
                    {
                        sbyte v = (sbyte)SerializerBinary.ReadByte(ref reader);
                        value = Unsafe.As<sbyte, T>(ref v);
                        break;
                    }
                    default: throw new InvalidOperationException("Unreachable: the underlying type was resolved in the static initializer.");
                }
            }
        }

    }
}