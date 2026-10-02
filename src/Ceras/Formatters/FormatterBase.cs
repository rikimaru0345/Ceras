using System.Buffers;
using System.Reflection;

namespace Ceras.Formatters
{
    public abstract class FormatterBase<T> : IFormatter<T>
    {
        public abstract void Serialize(IBufferWriter<byte> writer, T value);
        public abstract void Deserialize(ref SequenceReader<byte> reader, ref T value);

        /// <summary>
        /// Called by <see cref="CerasSerializer"/> through reflection once every dependency this
        /// formatter declares has been injected. The base implementation does nothing: a formatter that
        /// needs to act once its members are in place overrides it.
        /// <para>
        /// It is found by name with <see cref="BindingFlags.Instance"/> |
        /// <see cref="BindingFlags.NonPublic"/>, which also returns an inherited protected method — so a
        /// formatter that does not override this still has an Initialize to be found and invoked. Every
        /// formatter therefore has one, and nothing needs to override it just to be found.
        /// </para>
        /// </summary>
        protected virtual void Initialize() { }
        internal virtual void DeserializeToMember(ref SequenceReader<byte> reader, object container, MemberInfo member)
        {
            DeserializeUntyped(ref reader, container, member);
        }

        public virtual void SerializeUntyped(IBufferWriter<byte> writer, object value)
        {
            Serialize(writer, (T)value);
        }

        public virtual void DeserializeUntyped(ref SequenceReader<byte> reader, object container, MemberInfo member)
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
    }
}
